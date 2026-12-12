/*
 * Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System.Reflection;
using System.Xml.Linq;
using Nini.Config;
using OpenMetaverse;
using OpenSim.Framework;
using OpenSim.Region.CoreModules.World.Estate;
using OpenSim.Region.CoreModules.World.Land;
using OpenSim.Region.CoreModules.World.LightShare;
using OpenSim.Region.Framework.Interfaces;
using OpenSim.Region.Framework.Scenes;
using OpenSim.Tests.Common;
using Xunit;

namespace OpenSim.Region.CoreModules.Tests.World.LightShare;

/// <summary>What avatars are sent to hear while a weather preset shows.</summary>
public class WeatherSoundsTests : OpenSimTestCase
{
    /// <summary>A wind module whose wind is the same everywhere; it answers what a script's llWind gets (WindSpeed).</summary>
    private class FlatWind : DispatchProxy
    {
        public Vector3 Wind;

        protected override object Invoke(MethodInfo targetMethod, object[] args)
        {
            if (targetMethod.Name == "WindSpeed")
                return Wind;
            Type result = targetMethod.ReturnType;
            return result == typeof(void) || !result.IsValueType ? null : Activator.CreateInstance(result);
        }
    }

    private FlatWind _wind;

    private static readonly UUID RainLight = new("45feb3f1-a9f6-4e63-ae0f-f82c5baa53e8");
    private static readonly UUID RainHeavy = new("53f25ff7-2fb0-4a52-98b5-5c860d81e60f");
    private static readonly UUID Wind = new("3a9c8b9c-9c0e-434b-8ec2-3b3bf48da744");
    private static readonly UUID ThunderDistant = new("208ee12c-0999-4536-afad-21374c420965");
    private static readonly UUID ThunderClose = new("3bdcade0-5871-4fa4-a58c-3c30026b3e4c");

    private const byte Loop = (byte)SoundFlags.Loop;
    private const byte Stop = (byte)SoundFlags.Stop;

    private readonly UUID _owner = UUID.Random();
    private readonly SceneHelpers _helpers = new();
    private readonly UUID _regionId = UUID.Random();
    private long _now = 1_000_000;

    private TestScene _scene;
    private EnvironmentModule _env;

    private ScenePresence Start(Action<IConfig> weather = null, bool enabled = true, Vector3? wind = null)
    {
        var config = new IniConfigSource();
        config.AddConfig("ClientStack.LindenCaps").Set("Cap_EnvironmentSettings", "localhost");
        IConfig section = config.AddConfig("Weather");
        section.Set("enabled", enabled ? "true" : "false");
        weather?.Invoke(section);

        _env = new EnvironmentModule { SoundClock = () => _now, SoundRandom = new Random(1) };
        _scene = _helpers.SetupScene("Weather test region", _regionId, 1000, 1000, config);
        _scene.RegionInfo.EstateSettings.EstateOwner = _owner;
        if (wind is not null)
        {
            var module = DispatchProxy.Create<IWindModule, FlatWind>();
            _wind = (FlatWind)(object)module;
            _wind.Wind = wind.Value;
            _scene.RegisterModuleInterface<IWindModule>(module);
        }
        var land = new LandManagementModule();
        SceneHelpers.SetupSceneModules(_scene, config, _env, new TestEventQueueGetModule(), land, new EstateManagementModule());
        land.EventManagerOnNoLandDataFromStorage();
        _scene.Permissions.OnIssueEstateCommand += (user, ownerCommand) => user == _owner;
        _scene.Permissions.OnIsAdministrator += user => false;
        return SceneHelpers.AddScenePresence(_scene, _owner);
    }

    private static TestClient Client(ScenePresence presence) => (TestClient)presence.ControllingClient;

    private void Frame(long ms = 1000)
    {
        _now += ms;
        _scene.EventManager.TriggerOnFrame();
    }

    private void Preset(string name)
    {
        Assert.True(_env.SetWeatherPreset(_owner, name, 0));
        Frame();
    }

    /// <summary>The loop the viewer holds on the avatar after every message so far; zero for none.</summary>
    private static UUID LoopOn(ScenePresence presence)
    {
        UUID playing = UUID.Zero;
        foreach (var sent in Client(presence).AttachedSounds)
        {
            Assert.Equal(presence.UUID, sent.Object);
            playing = sent.Flags == Stop ? UUID.Zero : sent.Sound;
        }
        return playing;
    }

    private static int Triggers(ScenePresence presence, UUID sound)
        => Client(presence).TriggeredSounds.Count(t => t.Sound == sound);

    [Fact]
    public void Rain_PlaysTheLightRainLoopOnEachAvatar()
    {
        ScenePresence first = Start();
        ScenePresence second = SceneHelpers.AddScenePresence(_scene, UUID.Random());

        Preset("rain");

        foreach (ScenePresence presence in new[] { first, second })
        {
            Assert.Equal(RainLight, LoopOn(presence));
            Assert.Equal(Loop, Client(presence).AttachedSounds[^1].Flags);
            Assert.Empty(Client(presence).TriggeredSounds);
        }
    }

    [Fact]
    public void Thunderstorm_PlaysTheHeavyRainLoopAndRepeatsTheWind()
    {
        ScenePresence presence = Start();

        Preset("thunderstorm");

        Assert.Equal(RainHeavy, LoopOn(presence));
        Assert.Equal(1, Triggers(presence, Wind));
        Frame(9000);
        Assert.Equal(1, Triggers(presence, Wind));
        Frame(900);
        Assert.Equal(2, Triggers(presence, Wind));
    }

    [Fact]
    public void Thunderstorm_ThundersAtRandomIntervals_MostlyDistantSometimesClose()
    {
        ScenePresence presence = Start();
        Preset("thunderstorm");

        var gaps = new List<long>();
        long last = _now;
        int heard = 0;
        for (int i = 0; i < 12000; i++)
        {
            Frame(500);
            int now = Triggers(presence, ThunderDistant) + Triggers(presence, ThunderClose);
            if (now == heard)
                continue;
            Assert.Equal(heard + 1, now);
            heard = now;
            gaps.Add(_now - last);
            last = _now;
        }

        Assert.True(heard > 100, $"heard {heard}");
        Assert.All(gaps, gap => Assert.InRange(gap, 8000, 30500));
        Assert.True(gaps.Distinct().Count() > 10);
        int close = Triggers(presence, ThunderClose);
        Assert.InRange(close, 1, Triggers(presence, ThunderDistant) / 2);
    }

    [Fact]
    public void Overcast_PlaysTheWindLoop_WhateverTheWind()
    {
        ScenePresence presence = Start();

        Preset("overcast");
        Frame(60_000);

        Assert.Equal(Wind, LoopOn(presence));
        Assert.Empty(Client(presence).TriggeredSounds);
    }

    /// <summary>The gain of the loop the viewer holds on the avatar after every message so far.</summary>
    private static float GainOn(ScenePresence presence)
        => Client(presence).AttachedSounds.Last(s => s.Flags == Loop).Gain;

    [Theory]
    [InlineData(0f)]
    [InlineData(2f)]  // the speed the snow preset adds
    [InlineData(7.9f)]
    public void Snow_PlaysTheWindLoopQuietly_UnderTheStrongWindThreshold(float speed)
    {
        ScenePresence presence = Start(wind: new Vector3(speed, 0f, 0f));

        Preset("snow");
        Frame(60_000);

        Assert.Equal(Wind, LoopOn(presence));
        Assert.Equal(0.25f, GainOn(presence));
        Assert.Equal(0.25f, presence.OwnViewerLoopGain);
        Assert.Empty(Client(presence).TriggeredSounds);
    }

    [Theory]
    [InlineData(8f, 0f)]
    [InlineData(0f, -9f)]
    [InlineData(6f, 6f)]  // 8.5 m/s along the ground, in any direction
    public void Snow_PlaysTheWindLoopAtFullGain_AtAndAboveTheThreshold(float x, float y)
    {
        ScenePresence presence = Start(wind: new Vector3(x, y, 0f));

        Preset("snow");
        Frame(60_000);

        Assert.Equal(Wind, LoopOn(presence));
        Assert.Equal(1f, GainOn(presence));
        Assert.Equal(1f, presence.OwnViewerLoopGain);
    }

    [Fact]
    public void Snow_WindLoop_NeverStops_AndItsGainFollowsTheWind_WithRoomBetweenLoudAndQuiet()
    {
        ScenePresence presence = Start(wind: new Vector3(2f, 0f, 0f));
        Preset("snow");
        Assert.Equal(Wind, LoopOn(presence));
        Assert.Equal(0.25f, GainOn(presence));

        _wind.Wind = new Vector3(9f, 0f, 0f);
        Frame(5000);
        Assert.Equal(Wind, LoopOn(presence));
        Assert.Equal(1f, GainOn(presence));

        _wind.Wind = new Vector3(7f, 0f, 0f); // still gusty: no change at the threshold
        Frame(5000);
        Assert.Equal(1f, GainOn(presence));
        Frame(15_000); // the loop is sent a second time 10 s after the first, for a viewer that was not ready
        int sent = Client(presence).AttachedSounds.Count;
        Frame(5000);
        Assert.Equal(sent, Client(presence).AttachedSounds.Count);
        Assert.Equal(1f, GainOn(presence));

        _wind.Wind = new Vector3(4f, 0f, 0f);
        Frame(5000);
        Assert.Equal(Wind, LoopOn(presence));
        Assert.Equal(0.25f, GainOn(presence));
        Assert.Equal(0.25f, presence.OwnViewerLoopGain);
        Assert.Empty(Client(presence).AttachedSounds.Where(s => s.Flags == Stop));
    }

    [Fact]
    public void Snow_WindLoop_KeepsPlayingWhileTheAvatarWalks()
    {
        ScenePresence presence = Start(wind: new Vector3(2f, 0f, 0f));
        Preset("snow");
        int stops = Client(presence).AttachedSounds.Count(s => s.Flags == Stop);

        for (int i = 0; i < 40; i++)
        {
            presence.AbsolutePosition += new Vector3(4f, 0f, 0f); // about a walk's step per second
            Frame(1000);
        }

        Assert.Equal(Wind, LoopOn(presence));
        Assert.Equal(Wind, presence.OwnViewerLoopSound);
        Assert.Equal(stops, Client(presence).AttachedSounds.Count(s => s.Flags == Stop));
        Assert.Equal(0.25f, GainOn(presence));
    }

    [Theory]
    [InlineData("desert")]
    [InlineData("fog")]
    [InlineData("clear")]
    public void DesertFogAndClear_StopTheSoundAndPlayNothing(string preset)
    {
        ScenePresence presence = Start();
        Preset("thunderstorm");
        Assert.Equal(RainHeavy, LoopOn(presence));
        int triggered = Client(presence).TriggeredSounds.Count;

        Preset(preset);
        Frame(60_000);

        Assert.Equal(UUID.Zero, LoopOn(presence));
        Assert.Equal(triggered, Client(presence).TriggeredSounds.Count);
    }

    [Fact]
    public void Off_StopsTheLoopTheWindAndTheThunder()
    {
        ScenePresence presence = Start();
        Preset("thunderstorm");
        Assert.Equal(RainHeavy, LoopOn(presence));
        int triggered = Client(presence).TriggeredSounds.Count;

        Assert.True(_env.ClearWeatherOverlay(_owner, 0));
        Frame();
        Frame(60_000);

        Assert.Equal(UUID.Zero, LoopOn(presence));
        Assert.Equal(triggered, Client(presence).TriggeredSounds.Count);
    }

    [Fact]
    public void AScriptSky_StopsThePresetsSound()
    {
        ScenePresence presence = Start();
        Preset("rain");
        Assert.Equal(RainLight, LoopOn(presence));
        Assert.True(WeatherPresets.TryGet("rain", out ViewerEnvironment sky));

        Assert.True(_env.SetWeatherOverlay(_owner, sky, 0));
        Frame();

        Assert.Equal(UUID.Zero, LoopOn(presence));
    }

    [Fact]
    public void AnAvatarArrivingLater_HearsTheLoop()
    {
        ScenePresence first = Start();
        Preset("rain");
        Frame(60_000);

        ScenePresence late = SceneHelpers.AddScenePresence(_scene, UUID.Random());
        Frame();

        Assert.Equal(RainLight, LoopOn(late));
        Assert.Equal(RainLight, LoopOn(first));
    }

    [Fact]
    public void TheLoop_IsSentOnceMoreAfterTenSecondsAndThenLeftAlone()
    {
        ScenePresence presence = Start();
        Preset("rain");
        Assert.Single(Client(presence).AttachedSounds);

        Frame(10_000);
        Frame(10_000);
        Frame(60_000);

        Assert.Equal(2, Client(presence).AttachedSounds.Count);
    }

    [Fact]
    public void AnAvatarLeavingTheRegion_IsToldToStopTheLoop()
    {
        ScenePresence presence = Start();
        Preset("rain");
        Assert.Equal(RainLight, LoopOn(presence));

        _scene.EventManager.TriggerOnMakeChildAgent(presence);

        Assert.Equal(UUID.Zero, LoopOn(presence));
    }

    [Fact]
    public void ARegionRestartedWithASavedPreset_PlaysItsSound()
    {
        Start();
        Preset("rain");

        ScenePresence presence = Start();
        Frame();

        Assert.Equal(RainLight, LoopOn(presence));
    }

    [Fact]
    public void ARegionRestartedWithoutAPreset_IsSilent()
    {
        ScenePresence before = Start();
        Preset("rain");
        Assert.Equal(RainLight, LoopOn(before));
        Assert.True(_env.ClearWeatherOverlay(_owner, 0));

        ScenePresence presence = Start();
        Frame();

        Assert.Empty(Client(presence).AttachedSounds);
        Assert.Empty(Client(presence).TriggeredSounds);
    }

    [Fact]
    public void WithWeatherDisabled_NothingSounds()
    {
        ScenePresence presence = Start(enabled: false);

        Preset("thunderstorm");
        Frame(60_000);

        Assert.Empty(Client(presence).AttachedSounds);
        Assert.Empty(Client(presence).TriggeredSounds);
    }

    [Fact]
    public void ASoundSetting_ReplacesTheDefaultAndAnEmptyOneIsSilent()
    {
        UUID mine = UUID.Random();
        ScenePresence presence = Start(weather =>
        {
            weather.Set("sound_rain", mine.ToString());
            weather.Set("sound_wind", "");
        });

        Preset("rain");
        Assert.Equal(mine, LoopOn(presence));

        Preset("snow");
        Assert.Equal(UUID.Zero, LoopOn(presence));
    }

    private static string AppData()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string path = Path.Combine(dir.FullName, "Source", "OpenSim.Services.InventoryService", "AppData");
            if (Directory.Exists(path))
                return path;
        }
        throw new DirectoryNotFoundException("AppData");
    }

    private static Dictionary<string, string> Keys(XElement section)
        => section.Elements("Key").ToDictionary(k => (string)k.Attribute("Name"), k => (string)k.Attribute("Value"));

    [Fact]
    public void TheDefaultSounds_AreInTheAssetSetAsOggFiles()
    {
        string folder = Path.Combine(AppData(), "assets", "SoundsAssetSet");
        var assets = XDocument.Load(Path.Combine(folder, "SoundsAssetSet.xml"))
            .Root.Elements("Section").Select(Keys).ToList();

        foreach (UUID id in new[] { RainLight, RainHeavy, Wind, ThunderDistant, ThunderClose })
        {
            var asset = Assert.Single(assets, a => a["assetID"] == id.ToString());
            Assert.Equal("1", asset["assetType"]);
            byte[] data = File.ReadAllBytes(Path.Combine(folder, asset["fileName"]));
            Assert.Equal("OggS"u8.ToArray(), data[..4]);
        }
    }

    [Fact]
    public void TheDefaultSounds_AreItemsInTheSoundsLibrary()
    {
        var items = XDocument.Load(Path.Combine(AppData(), "inventory", "SoundsLibrary", "SoundsLibraryItems.xml"))
            .Root.Elements("Section").Select(Keys).ToList();

        foreach (UUID id in new[] { RainLight, RainHeavy, Wind, ThunderDistant, ThunderClose })
        {
            var item = Assert.Single(items, i => i["assetID"] == id.ToString());
            Assert.Equal("c1284980-b9be-11dc-95ff-0800200c9a66", item["folderID"]);
            Assert.Equal("1", item["assetType"]);
            Assert.Equal("1", item["inventoryType"]);
        }
        Assert.Equal(items.Count, items.Select(i => i["inventoryID"]).Distinct().Count());
    }

    [Fact]
    public void TheLoopPlaying_IsTheOneTheAvatarsOwnFullUpdateNames()
    {
        ScenePresence presence = Start();
        Assert.Equal(UUID.Zero, presence.OwnViewerLoopSound);

        Preset("rain");
        Assert.Equal(RainLight, presence.OwnViewerLoopSound);

        Preset("thunderstorm");
        Assert.Equal(RainHeavy, presence.OwnViewerLoopSound);

        Assert.True(_env.ClearWeatherOverlay(_owner, 0));
        Frame();
        Assert.Equal(UUID.Zero, presence.OwnViewerLoopSound);
    }

    [Fact]
    public void AnAvatarLeavingTheRegion_NoLongerNamesTheLoop()
    {
        ScenePresence presence = Start();
        Preset("rain");

        _scene.EventManager.TriggerOnMakeChildAgent(presence);

        Assert.Equal(UUID.Zero, presence.OwnViewerLoopSound);
    }
}
