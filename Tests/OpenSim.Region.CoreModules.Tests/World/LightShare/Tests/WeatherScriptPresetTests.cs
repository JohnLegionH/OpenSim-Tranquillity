/*
 * Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System.Net;
using System.Reflection;
using Nini.Config;
using OpenMetaverse;
using OpenMetaverse.StructuredData;
using OpenSim.Framework;
using OpenSim.Framework.Servers.HttpServer;
using OpenSim.Region.CoreModules.World.Estate;
using OpenSim.Region.CoreModules.World.Land;
using OpenSim.Region.CoreModules.World.LightShare;
using OpenSim.Region.CoreModules.World.Wind;
using OpenSim.Region.Framework.Interfaces;
using OpenSim.Region.Framework.Scenes;
using OpenSim.Tests.Common;
using Xunit;
using Caps = OpenSim.Framework.Capabilities.Caps;

namespace OpenSim.Region.CoreModules.Tests.World.LightShare;

/// <summary>
/// The weather state and the weather preset that shows are one thing: a state set under a preset's name, as the
/// weather script functions set it, shows that preset, and a preset set or cleared on the module, as the console
/// does it, sets the state.
/// </summary>
public class WeatherScriptPresetTests : OpenSimTestCase
{
    private static readonly UUID RainLight = new("45feb3f1-a9f6-4e63-ae0f-f82c5baa53e8");
    private static readonly UUID RainHeavy = new("53f25ff7-2fb0-4a52-98b5-5c860d81e60f");

    private class WeatherWind : DispatchProxy
    {
        public IWeatherState Weather = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == "get_Weather")
                return Weather;
            Type result = targetMethod.ReturnType;
            return result == typeof(void) || !result.IsValueType ? null : Activator.CreateInstance(result);
        }
    }

    private readonly UUID _owner = UUID.Random();
    private readonly UUID _object = UUID.Random();
    private readonly SceneHelpers _helpers = new();
    private readonly UUID _regionId = UUID.Random();
    private long _now = 1_000_000;

    private TestScene _scene = null!;
    private EnvironmentModule _env = null!;
    private IWeatherState _weather = null!;
    private ScenePresence _presence = null!;
    private readonly List<string> _changes = new();

    // A second call is the same region started again: one SceneHelpers keeps one data store.
    private void Start(bool enabled = true, float maxTransition = 3600f)
    {
        var config = new IniConfigSource();
        config.AddConfig("ClientStack.LindenCaps").Set("Cap_EnvironmentSettings", "localhost");
        config.AddConfig("Weather").Set("enabled", enabled ? "true" : "false");

        _env = new EnvironmentModule { SoundClock = () => _now, SoundRandom = new Random(1) };
        _scene = _helpers.SetupScene("Weather test region", _regionId, 1000, 1000, config);
        _scene.RegionInfo.EstateSettings.EstateOwner = _owner;

        var wind = DispatchProxy.Create<IWindModule, WeatherWind>();
        _weather = ((WeatherWind)(object)wind).Weather = new WeatherState(enabled, new WeatherLimits { MaxTransitionSeconds = maxTransition }, () => _now);
        _changes.Clear();
        _weather.WeatherChanged += now => _changes.Add(now.State);
        _scene.RegisterModuleInterface<IWindModule>(wind);

        var land = new LandManagementModule();
        SceneHelpers.SetupSceneModules(_scene, config, _env, new TestEventQueueGetModule(), land, new EstateManagementModule());
        land.EventManagerOnNoLandDataFromStorage();
        _scene.Permissions.OnIssueEstateCommand += (user, ownerCommand) => user == _owner;
        _scene.Permissions.OnIsAdministrator += user => false;
        _presence = SceneHelpers.AddScenePresence(_scene, _owner);
    }

    private TestClient Client => (TestClient)_presence.ControllingClient;

    private void Frame(long ms = 1000)
    {
        _now += ms;
        _scene.EventManager.TriggerOnFrame();
    }

    // What the weather script functions do once the caller has passed the estate check.
    private int ScriptSets(string state, float intensity = 1f, float transition = 0f)
    {
        _now += 6000; // past the least interval between changes
        int result = _weather.Set(state, intensity, transition, _object, _owner);
        Frame();
        return result;
    }

    private bool Shows => _env.ViewerParcelEnvironmentVersion(5) == -1;

    private string RegionRead()
    {
        var request = new TestOSHttpRequest { HttpMethod = "GET" };
        var response = new TestOSHttpResponse();
        var caps = new Caps(new BaseHttpServer(9), "sim.example.org", 9000, "/CAPS/" + UUID.Random(), _owner, "Weather");
        _env.processExtEnv(request, response, _owner, caps);
        Assert.Equal((int)HttpStatusCode.OK, response.StatusCode);
        return OSDParser.SerializeLLSDXmlString(OSDParser.Deserialize(response.RawBuffer));
    }

    private UUID Loop()
    {
        UUID playing = UUID.Zero;
        foreach (var sent in Client.AttachedSounds)
            playing = sent.Flags == (byte)SoundFlags.Stop ? UUID.Zero : sent.Sound;
        return playing;
    }

    private int Flashes() => Client.GenericMessages.Count(m => m.Method == "PushExpEnvironment");

    [Theory]
    [InlineData("clear")]
    [InlineData("overcast")]
    [InlineData("rain")]
    [InlineData("thunderstorm")]
    [InlineData("snow")]
    [InlineData("desert")]
    [InlineData("fog")]
    public void AStateNamedForAPresetShowsThatPreset(string name)
    {
        Start();

        Assert.Equal(WeatherResult.Changed, ScriptSets(name, 0.5f));

        Assert.Contains("Weather " + name, RegionRead());
        Assert.Equal(name, _weather.Current.State);
        Assert.Equal(0.5f, _weather.Current.TargetIntensity);
        Assert.Equal(new[] { name }, _changes);
    }

    [Fact]
    public void APresetSetByScriptSoundsAndFlashes()
    {
        Start();

        ScriptSets("thunderstorm");

        Assert.Equal(RainHeavy, Loop());
        for (int i = 0; i < 40; i++)
            Frame();
        Assert.True(Flashes() > 0, "no flash");
    }

    [Fact]
    public void APresetSetByScriptShowsAgainAfterARestart()
    {
        Start();
        ScriptSets("rain", 0.4f);

        Start();
        Frame();

        Assert.Contains("Weather rain", RegionRead());
        Assert.Equal(RainLight, Loop());
        Assert.Equal("rain", _weather.Current.State);
        Assert.Equal(1f, _weather.Current.TargetIntensity);
        Assert.Equal(0, _weather.Current.Serial);
        Assert.Empty(_changes);
    }

    [Fact]
    public void TheStateOffTakesThePresetAwayAndItStaysAwayAfterARestart()
    {
        Start();
        ScriptSets("rain");
        Assert.True(Shows);

        Assert.Equal(WeatherResult.Changed, ScriptSets("off", 0f));

        Assert.False(Shows);
        Assert.Equal(UUID.Zero, Loop());
        Start();
        Assert.False(Shows);
        Assert.Equal(string.Empty, _weather.Current.State);
    }

    [Fact]
    public void ANameThatIsNoPresetEndsTheShowingPreset()
    {
        Start();
        ScriptSets("rain");
        Assert.True(Shows);

        Assert.Equal(WeatherResult.Changed, ScriptSets("storm"));

        Assert.False(Shows);
        Assert.Equal(UUID.Zero, Loop());
        Start();
        Assert.False(Shows);
    }

    [Fact]
    public void ANameThatIsNoPresetShowsNothingAndLeavesACallersOwnSky()
    {
        Start();
        ScriptSets("storm");
        Assert.False(Shows);

        Assert.True(WeatherPresets.TryGet("fog", out ViewerEnvironment sky));
        Assert.True(_env.SetWeatherOverlay(_owner, sky, 0));
        ScriptSets("breeze");

        Assert.True(Shows);
    }

    [Fact]
    public void APresetSetOnTheModuleSetsTheStateOnceAndIsNotHeldBackByTheInterval()
    {
        Start();

        Assert.True(_env.SetWeatherPreset(_owner, "rain", 0));
        Assert.True(_env.SetWeatherPreset(_owner, "snow", 0));
        Assert.True(_env.SetWeatherPreset(_owner, "snow", 0));

        Assert.Equal("snow", _weather.Current.State);
        Assert.Equal(1f, _weather.Current.TargetIntensity);
        Assert.Equal(new[] { "rain", "snow" }, _changes);
        Assert.Contains("Weather snow", RegionRead());
    }

    [Fact]
    public void ClearingOnTheModuleSetsTheStateOffOnce()
    {
        Start();
        ScriptSets("rain");

        Assert.True(_env.ClearWeatherOverlay(_owner, 0));
        Assert.True(_env.ClearWeatherOverlay(_owner, 0));

        Assert.False(Shows);
        Assert.Equal("off", _weather.Current.State);
        Assert.Equal(0f, _weather.Current.TargetIntensity);
        Assert.Equal(new[] { "rain", "off" }, _changes);
    }

    [Fact]
    public void ATransitionLongerThanTheRegionAllowsStillChangesTheState()
    {
        Start(maxTransition: 2f);

        Assert.True(_env.SetWeatherPreset(_owner, "rain", 5));
        Assert.Equal("rain", _weather.Current.State);
        Assert.True(_env.ClearWeatherOverlay(_owner, 5));
        Assert.Equal("off", _weather.Current.State);

        Assert.True(_env.SetWeatherPreset(_owner, "snow", 5));
        Assert.True(WeatherPresets.TryGet("fog", out ViewerEnvironment sky));
        Assert.True(_env.SetWeatherOverlay(_owner, sky, 5));
        Assert.Equal("off", _weather.Current.State);
    }

    [Fact]
    public void TurningTheWeatherOffUnderAShortMaxTransitionLeavesNoPresetInTheState()
    {
        Start(maxTransition: 2f);
        Assert.Equal(WeatherResult.Changed, ScriptSets("rain"));
        _changes.Clear();

        Assert.True(_env.ClearWeatherOverlay(_owner, 5));

        Assert.False(Shows);
        Assert.Equal("off", _weather.Current.State);
        Assert.Equal(new[] { "off" }, _changes);
        // A script that asks for the same weather again is a change, and the preset shows again.
        Assert.Equal(WeatherResult.Changed, ScriptSets("rain"));
        Assert.True(Shows);
    }

    [Fact]
    public void ClearingWithNoPresetShowingLeavesTheState()
    {
        Start();
        ScriptSets("storm", 0.7f);

        Assert.True(_env.ClearWeatherOverlay(_owner, 0));

        Assert.Equal("storm", _weather.Current.State);
        Assert.Equal(new[] { "storm" }, _changes);
    }

    [Fact]
    public void ACallersOwnSkyInPlaceOfAPresetSetsTheStateOff()
    {
        Start();
        ScriptSets("rain");

        Assert.True(WeatherPresets.TryGet("fog", out ViewerEnvironment sky));
        Assert.True(_env.SetWeatherOverlay(_owner, sky, 0));

        Assert.True(Shows);
        Assert.Equal("off", _weather.Current.State);
        Assert.Equal(new[] { "rain", "off" }, _changes);
    }

    [Fact]
    public void ANewIntensityForTheShowingPresetDoesNotSendTheSkyAgain()
    {
        Start();
        ScriptSets("rain", 1f);
        Assert.True(Shows);
        string before = RegionRead();

        Assert.Equal(WeatherResult.Changed, ScriptSets("rain", 0.2f));

        Assert.Equal(before, RegionRead());
        Assert.Equal(new[] { "rain", "rain" }, _changes);
    }

    [Fact]
    public void WithWeatherOffThePresetStillShowsAndTheStateIsLeftAlone()
    {
        Start(enabled: false);

        Assert.True(_env.SetWeatherPreset(_owner, "rain", 0));

        Assert.True(Shows);
        Assert.Same(WeatherSnapshot.Initial, _weather.Current);
    }
}
