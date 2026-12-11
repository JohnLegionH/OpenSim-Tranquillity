/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using InWorldz.Phlox.Types;
using Nini.Config;
using OpenMetaverse;
using OpenSim.Region.CoreModules.World.Wind;
using OpenSim.Region.Framework.Interfaces;
using Phlox.ScriptEngine;
using Xunit;

namespace InWorldz.Phlox.Tests;

/// <summary>
/// What llWind and iwWind return in Phlox on a region with the real wind module on ZephyrWind: the region's wind plus
/// the preset's while a script has set the weather to a thunderstorm, and the region's own wind after "off".
/// </summary>
// Each test owns its harness, scene and wind module and reads no clock of its own, so the class runs in parallel.
public class WeatherPresetWindScriptTests
{
    private static LSLSystemAPI Api(SchedulerHarness h) => new LSLSystemAPI(h.Engine, h.Prim, h.Prim.LocalId, UUID.Random());

    private static WindModule StartWind(SchedulerHarness h)
    {
        // Flat ground above the water, so that the terrain bends no wind and the region's wind is the configured one.
        h.Scene.RegionInfo.RegionSettings.WaterHeight = 0f;
        for (int x = 0; x < h.Scene.Heightmap.Width; x++)
            for (int y = 0; y < h.Scene.Heightmap.Height; y++)
                h.Scene.Heightmap[x, y] = 0f;
        h.Prim.ParentGroup.AbsolutePosition = new Vector3(100f, 100f, 50f);

        var config = new IniConfigSource();
        IConfig wind = config.AddConfig("Wind");
        wind.Set("wind_plugin", "ZephyrWind");
        wind.Set("avg_strength", "7");
        wind.Set("avg_direction", "90");
        wind.Set("var_strength", "0");
        wind.Set("var_direction", "0");
        IConfig weather = config.AddConfig("Weather");
        weather.Set("enabled", "true");
        weather.Set("min_change_interval", "0");

        var module = new WindModule();
        module.Initialise(config);
        module.AddRegion(h.Scene);
        // The wind model fills its cells when it updates.
        ((IWindModelPlugin)typeof(WindModule).GetField("m_activeWindPlugin",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(module)!).WindUpdate(0);
        return module;
    }

    private static SchedulerHarness Harness()
    {
        var h = new SchedulerHarness(cfg => cfg.AddConfig("OSSL").Set("OSFunctionThreatLevel", "Severe"));
        h.Scene.Permissions.OnIssueEstateCommand += (user, ownerCommand) => user == h.Prim.OwnerID;
        return h;
    }

    [Fact]
    public void llWindReadsTheRegionsWindPlusAThunderstormsAndTheRegionsOwnAfterOff()
    {
        using var h = Harness();
        StartWind(h);
        LSLSystemAPI api = Api(h);
        Vector3 region = api.llWind(Vector3.Zero);
        Assert.Equal(0f, region.X, 2);
        Assert.Equal(7f, region.Y, 2);

        Assert.Equal(WeatherResult.Changed, api.iwSetWeather("thunderstorm", 1f, 0f));
        Vector3 storm = api.llWind(Vector3.Zero);

        // 14 m/s along the region's wind direction, gusting between 0.55 and 1.45 times that; llWind has no vertical part.
        Assert.Equal(0f, storm.X, 2);
        Assert.InRange(storm.Y - region.Y, 7.5f, 20.5f);
        Assert.Equal(0f, storm.Z);

        Assert.Equal(WeatherResult.Changed, api.iwSetWeather("off", 0f, 0f));
        Assert.Equal(region, api.llWind(Vector3.Zero));
    }

    [Fact]
    public void iwWindReadsTheSameAddedWindAndPutsTheRegionsBack()
    {
        using var h = Harness();
        StartWind(h);
        LSLSystemAPI api = Api(h);
        Vector3 region = api.iwWind(Vector3.Zero);

        Assert.Equal(WeatherResult.Changed, api.iwSetWeather("thunderstorm", 1f, 0f));
        Vector3 storm = api.iwWind(Vector3.Zero);

        Assert.InRange(storm.Y - region.Y, 7.5f, 20.5f);
        Assert.Equal(WeatherResult.Changed, api.iwSetWeather("off", 0f, 0f));
        Assert.Equal(region, api.iwWind(Vector3.Zero));
    }
}
