/*
 * Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System.Reflection;
using Nini.Config;
using OpenMetaverse;
using OpenSim.Region.CoreModules.World.LightShare;
using OpenSim.Region.CoreModules.World.Wind;
using OpenSim.Region.Framework.Interfaces;
using OpenSim.Tests.Common;
using Xunit;

namespace OpenSim.Region.CoreModules.Tests.World.Wind;

/// <summary>
/// A weather preset's name as the weather state adds that preset's wind to ZephyrWind's: in what the module reports
/// and in the array viewers get. Any other state, weather off, preset_wind off or another wind plugin adds nothing.
/// </summary>
// Each test owns its scene, module and clock.
public class WeatherPresetWindTests : OpenSimTestCase
{
    private static readonly Vector3 Surface = new(100f, 100f, 5f);
    private static readonly Vector3 Aloft = new(100f, 100f, 500f);
    private static readonly Vector3 Under = new(100f, 100f, -5f);

    private long _now = 1_000_000;
    private TestScene _scene = null!;
    private WindModule _module = null!;
    private IWeatherState _weather = null!;

    private void Start(bool enabled = true, string? presetWind = null, string plugin = "ZephyrWind")
    {
        _scene = new SceneHelpers().SetupScene("Preset wind test region", UUID.Random(), 1000, 1000, 256, 256, new IniConfigSource());
        _scene.RegionInfo.RegionSettings.WaterHeight = 0f;
        // Flat ground, so that the terrain bends no wind and the region's wind is the configured one.
        for (int x = 0; x < _scene.Heightmap.Width; x++)
            for (int y = 0; y < _scene.Heightmap.Height; y++)
                _scene.Heightmap[x, y] = 0f;

        var config = new IniConfigSource();
        IConfig wind = config.AddConfig("Wind");
        wind.Set("wind_plugin", plugin);
        wind.Set("avg_strength", "7");
        wind.Set("avg_direction", "90");
        wind.Set("var_strength", "0");
        wind.Set("var_direction", "0");
        IConfig weather = config.AddConfig("Weather");
        weather.Set("enabled", enabled ? "true" : "false");
        if (presetWind != null)
            weather.Set("preset_wind", presetWind);

        _module = new WindModule();
        _module.Initialise(config);
        // The module reads its weather state's clock from the state it made; the test puts its own in that place.
        _weather = new WeatherState(enabled, new WeatherLimits(), () => _now);
        typeof(WindModule).GetField("m_weather", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_module, _weather);
        _module.AddRegion(_scene);
        Update();
    }

    private void Update() => Plugin.WindUpdate(0);

    private IWindModelPlugin Plugin =>
        (IWindModelPlugin)typeof(WindModule).GetField("m_activeWindPlugin", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_module)!;

    private void Set(string state, float intensity = 1f, float transition = 0f)
    {
        Assert.Equal(WeatherResult.Changed, _weather.Set(state, intensity, transition, UUID.Zero, UUID.Zero, true));
    }

    private float Speed(Vector3 at) => _module.WindSpeedAt(at).Length();

    // The control for a test that expects nothing to be added: with nothing holding it back, rain does add its wind.
    private void RainAddsItsWindByDefault()
    {
        Start();
        Set("rain");
        Assert.Equal(13f, Speed(Surface), 2);
    }

    // The speed at the surface over a minute of the test clock.
    private List<float> AMinute()
    {
        var speeds = new List<float>();
        for (int i = 0; i < 600; i++)
        {
            _now += 100;
            speeds.Add(Speed(Surface));
        }
        return speeds;
    }

    [Theory]
    [InlineData("overcast", 3f)]
    [InlineData("rain", 6f)]
    [InlineData("snow", 2f)]
    [InlineData("desert", 2f)]
    [InlineData("fog", 1f)]
    public void ASteadyPresetAddsItsSpeedAlongTheRegionsWindDirection(string preset, float added)
    {
        Start();

        Set(preset);

        foreach (Vector3 at in new[] { Surface, Aloft })
        {
            Vector3 wind = _module.WindSpeedAt(at);
            Assert.Equal(0f, wind.X, 2);
            Assert.Equal(7f + added, wind.Y, 2);
            Assert.Equal(0f, wind.Z, 2);
            Assert.Equal(wind, _module.WindSpeed((int)at.X, (int)at.Y, (int)at.Z));
        }
        Assert.All(AMinute(), speed => Assert.Equal(7f + added, speed, 2));
    }

    [Fact]
    public void AThunderstormIsStrongAndGusty()
    {
        Start();

        Set("thunderstorm");
        List<float> added = AMinute().Select(speed => speed - 7f).ToList();

        Assert.InRange(added.Average(), 12.5f, 15.5f);
        Assert.InRange(added.Min(), 6f, 10f);
        Assert.InRange(added.Max(), 18f, 22f);
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("off")]
    [InlineData("storm")]
    public void OffClearAndOtherNamesPutBackExactlyTheRegionsWind(string state)
    {
        Start();
        Vector3 before = _module.WindSpeedAt(Surface);
        Vector2[] array = Plugin.WindLLClientArray();
        Set("rain");
        Assert.NotEqual(before, _module.WindSpeedAt(Surface));

        Set(state);

        Assert.Equal(before, _module.WindSpeedAt(Surface));
        Assert.Equal(array, Plugin.WindLLClientArray());
    }

    [Fact]
    public void TheViewerArrayCarriesThePresetWind()
    {
        Start();

        Set("rain");

        Assert.All(Plugin.WindLLClientArray(), cell => Assert.Equal(13f, cell.Y, 2));
    }

    [Fact]
    public void IntensityScalesThePresetWindAndATransitionRampsIt()
    {
        Start();

        Set("rain", 0.5f, 10f);
        Assert.Equal(7f, Speed(Surface), 2);
        _now += 5000;
        Assert.Equal(8.5f, Speed(Surface), 2);
        _now += 5000;
        Assert.Equal(10f, Speed(Surface), 2);
        Set("rain", 1f);
        Assert.Equal(13f, Speed(Surface), 2);
    }

    [Fact]
    public void ARestoredStateHasItsWind()
    {
        Start();

        _weather.Restore("rain", 0, UUID.Random());

        Assert.Equal(13f, Speed(Surface), 2);
    }

    [Fact]
    public void TheWaterCurrentAndAScriptsFixedCellAreLeftAlone()
    {
        Start();
        Vector3 under = _module.WindSpeedAt(Under);
        _module.WindSet((int)WindConstants.WindSpeedFixed, Aloft, new Vector3(1f, 2f, 0f));
        Set("rain");
        Assert.Equal(13f, Speed(Surface), 2);
        Assert.Equal(under, _module.WindSpeedAt(Under));

        Set("off");

        Assert.Equal(new Vector3(1f, 2f, 0f), _module.WindSpeedAt(new Vector3(96f, 96f, 500f)));
    }

    [Fact]
    public void AWindVolumeAddsOnTopAndStaysWhenThePresetGoes()
    {
        Start();
        var spec = new WindVolumeSpec
        {
            Shape = WindVolumeShape.Sphere,
            Center = Surface,
            Radius = 20f,
            FalloffStart = 1f,
            LifetimeSeconds = 3000f,
            Velocity = new Vector3(5f, 0f, 0f),
        };
        int handle = _module.WindVolumes.Create(UUID.Random(), UUID.Random(), UUID.Random(), spec);
        Assert.True(handle > 0);

        Set("rain");
        Assert.True(Vector3.Distance(new Vector3(5f, 13f, 0f), _module.WindSpeedAt(Surface)) < 0.001f);

        Set("off");
        Assert.True(Vector3.Distance(new Vector3(5f, 7f, 0f), _module.WindSpeedAt(Surface)) < 0.001f);
        Assert.Equal(1, _module.WindVolumes.Count);
    }

    [Fact]
    public void WithPresetWindOffAPresetAddsNothing()
    {
        RainAddsItsWindByDefault();
        Start(presetWind: "false");

        Set("rain");

        Assert.Equal(7f, Speed(Surface), 2);
    }

    [Fact]
    public void AWordThatIsNotTrueOrFalseLeavesPresetWindOn()
    {
        Start(presetWind: "perhaps");

        Set("rain");

        Assert.Equal(13f, Speed(Surface), 2);
    }

    [Fact]
    public void WithWeatherOffNothingIsAdded()
    {
        RainAddsItsWindByDefault();
        Start(enabled: false);

        Assert.Equal(WeatherResult.Disabled, _weather.Set("rain", 1f, 0f, UUID.Zero, UUID.Zero, true));

        Assert.Equal(7f, Speed(Surface), 2);
    }

    [Theory]
    [InlineData("SimpleRandomWind")]
    [InlineData("ConfigurableWind")]
    public void AnotherWindPluginGetsNoPresetWind(string plugin)
    {
        RainAddsItsWindByDefault();
        Start(plugin: plugin);
        Vector3 before = _module.WindSpeedAt(Surface);
        Vector2[] array = (Vector2[])Plugin.WindLLClientArray().Clone();

        Set("thunderstorm");

        Assert.Equal(before, _module.WindSpeedAt(Surface));
        Assert.Equal(array, Plugin.WindLLClientArray());
    }

    [Fact]
    public void EveryWeatherPresetButClearHasAWind()
    {
        Assert.All(WeatherPresets.Names, name => Assert.Equal(name != "clear", PresetWind.BaseSpeed(name) > 0f));
    }
}
