/*
 * Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System.Text;
using Nini.Config;
using OpenMetaverse;
using OpenMetaverse.StructuredData;
using OpenSim.Framework;
using OpenSim.Region.CoreModules.World.Estate;
using OpenSim.Region.CoreModules.World.Land;
using OpenSim.Region.CoreModules.World.LightShare;
using OpenSim.Region.Framework.Scenes;
using OpenSim.Tests.Common;
using Xunit;

namespace OpenSim.Region.CoreModules.Tests.World.LightShare;

/// <summary>
/// The lightning of a thunderstorm: a brief sky change sent to each viewer as a partial environment push with no
/// transition, taken away again at once, shortly before each thunder.
/// </summary>
public class WeatherLightningTests : OpenSimTestCase
{
    private static readonly UUID ThunderDistant = new("208ee12c-0999-4536-afad-21374c420965");
    private static readonly UUID ThunderClose = new("3bdcade0-5871-4fa4-a58c-3c30026b3e4c");

    private const long Step = 100;

    private readonly UUID _owner = UUID.Random();
    private readonly SceneHelpers _helpers = new();
    private readonly UUID _regionId = UUID.Random();
    private long _now = 1_000_000;

    private TestScene _scene;
    private EnvironmentModule _env;

    private sealed record Flash(long At, double Brightness)
    {
        public long ClearedAt { get; set; }
    }

    private sealed record Thunder(long At, bool Close);

    private sealed class Seen(ScenePresence presence)
    {
        public ScenePresence Presence { get; } = presence;
        public List<Flash> Flashes { get; } = new();
        public List<Thunder> Thunders { get; } = new();
        public int Messages;
        public int Triggers;
    }

    private ScenePresence Start(Action<IConfig> weather = null, bool enabled = true)
    {
        var config = new IniConfigSource();
        config.AddConfig("ClientStack.LindenCaps").Set("Cap_EnvironmentSettings", "localhost");
        IConfig section = config.AddConfig("Weather");
        section.Set("enabled", enabled ? "true" : "false");
        weather?.Invoke(section);

        _env = new EnvironmentModule { SoundClock = () => _now, SoundRandom = new Random(1) };
        _scene = _helpers.SetupScene("Weather test region", _regionId, 1000, 1000, config);
        _scene.RegionInfo.EstateSettings.EstateOwner = _owner;
        var land = new LandManagementModule();
        SceneHelpers.SetupSceneModules(_scene, config, _env, new TestEventQueueGetModule(), land, new EstateManagementModule());
        land.EventManagerOnNoLandDataFromStorage();
        _scene.Permissions.OnIssueEstateCommand += (user, ownerCommand) => user == _owner;
        _scene.Permissions.OnIsAdministrator += user => false;
        return SceneHelpers.AddScenePresence(_scene, _owner);
    }

    private static TestClient Client(ScenePresence presence) => (TestClient)presence.ControllingClient;

    /// <summary>The environment pushes the avatar was sent, among the other generic messages.</summary>
    private static List<(string Method, UUID Invoice, List<byte[]> Params)> Pushes(ScenePresence presence)
        => Client(presence).GenericMessages.Where(m => m.Method == "PushExpEnvironment").ToList();

    private void Preset(string name)
    {
        Assert.True(_env.SetWeatherPreset(_owner, name, 0));
        Frame();
    }

    private void Frame(long ms = Step)
    {
        _now += ms;
        _scene.EventManager.TriggerOnFrame();
    }

    private static OSDMap Body((string Method, UUID Invoice, List<byte[]> Params) message)
        => (OSDMap)OSDParser.DeserializeLLSDNotation(Encoding.UTF8.GetString(message.Params[0]));

    private static bool IsFlash((string Method, UUID Invoice, List<byte[]> Params) message)
        => Body(message)["action"].AsString() == "PushPartialEnvironment";

    private static OSDMap Sky((string Method, UUID Invoice, List<byte[]> Params) message)
        => (OSDMap)((OSDMap)((OSDMap)Body(message)["action_data"])["settings"])["sky"];

    private static double Ambient(ScenePresence presence, int from)
        => Pushes(presence).Skip(from).Where(IsFlash).Select(Sky)
            .Where(sky => sky.ContainsKey("legacy_haze"))
            .Select(sky => ((OSDArray)((OSDMap)sky["legacy_haze"])["ambient"])[0].AsReal()).First();

    private void Collect(Seen seen)
    {
        var messages = Pushes(seen.Presence);
        var fresh = messages.Skip(seen.Messages).ToList();
        if (fresh.Any(IsFlash))
            seen.Flashes.Add(new Flash(_now, Ambient(seen.Presence, seen.Messages)));
        else if (fresh.Count > 0 && seen.Flashes.Count > 0 && seen.Flashes[^1].ClearedAt == 0)
            seen.Flashes[^1].ClearedAt = _now;
        seen.Messages = messages.Count;

        var triggers = Client(seen.Presence).TriggeredSounds;
        foreach (var sound in triggers.Skip(seen.Triggers))
        {
            if (sound.Sound == ThunderDistant || sound.Sound == ThunderClose)
                seen.Thunders.Add(new Thunder(_now, sound.Sound == ThunderClose));
        }
        seen.Triggers = triggers.Count;
    }

    private void Run(long ms, params Seen[] seen)
    {
        for (long passed = 0; passed < ms; passed += Step)
        {
            Frame();
            foreach (Seen one in seen)
                Collect(one);
        }
    }

    /// <summary>Frames until the avatar is sent a flash.</summary>
    private void UntilFlash(ScenePresence presence)
    {
        int had = Pushes(presence).Count(IsFlash);
        for (int i = 0; i < 400 && Pushes(presence).Count(IsFlash) == had; i++)
            Frame();
        Assert.True(Pushes(presence).Count(IsFlash) > had, "no flash");
    }

    private static void AssertCleared(ScenePresence presence)
    {
        var messages = Pushes(presence);
        Assert.NotEmpty(messages);
        Assert.False(IsFlash(messages[^1]), "the flash is still on the viewer");
    }

    [Fact]
    public void EachThunder_HasAShortFlashJustBeforeIt()
    {
        var seen = new Seen(Start());
        Preset("thunderstorm");

        Run(900_000, seen);

        Assert.True(seen.Thunders.Count > 20, $"thunders {seen.Thunders.Count}");
        Assert.InRange(seen.Flashes.Count - seen.Thunders.Count, 0, 1);
        for (int i = 0; i < seen.Thunders.Count; i++)
        {
            Flash flash = seen.Flashes[i];
            Assert.InRange(seen.Thunders[i].At - flash.At, Step, 3200);
            Assert.InRange(flash.ClearedAt - flash.At, Step, 400);
        }
    }

    [Fact]
    public void ACloseStrike_IsBrighterAndItsThunderSooner()
    {
        var seen = new Seen(Start());
        Preset("thunderstorm");

        Run(900_000, seen);

        Assert.True(seen.Flashes.Count >= seen.Thunders.Count, $"{seen.Flashes.Count} flashes for {seen.Thunders.Count} thunders");
        var strikes = seen.Thunders.Select((thunder, i) => (thunder.Close, seen.Flashes[i].Brightness,
            Delay: thunder.At - seen.Flashes[i].At)).ToList();
        var close = strikes.Where(s => s.Close).ToList();
        var distant = strikes.Where(s => !s.Close).ToList();
        Assert.NotEmpty(close);
        Assert.NotEmpty(distant);
        Assert.True(close.Min(s => s.Brightness) > distant.Max(s => s.Brightness));
        Assert.True(close.Max(s => s.Delay) < distant.Min(s => s.Delay));
    }

    [Fact]
    public void AFlash_IsAnInstantSkyPushThatFitsInAViewerMessage()
    {
        ScenePresence presence = Start();
        Preset("thunderstorm");

        UntilFlash(presence);
        Frame(3000);

        var messages = Pushes(presence);
        var keys = new List<string>();
        foreach (var message in messages)
        {
            Assert.Equal(messages[0].Invoice, message.Invoice);
            Assert.NotEqual(UUID.Zero, message.Invoice);
            // The viewer reads the first parameter alone, and a parameter holds 255 bytes at most.
            Assert.InRange(message.Params[0].Length, 1, 255);
            Assert.Equal(3, message.Params.Count);
            var data = (OSDMap)Body(message)["action_data"];
            Assert.Equal(0.0, data["transition_time"].AsReal());
            if (IsFlash(message))
                keys.AddRange(Sky(message).Keys);
            else
                Assert.Equal("ClearEnvironment", Body(message)["action"].AsString());
        }
        Assert.Equal(new[] { "cloud_color", "legacy_haze", "sunlight_color" }, keys.Order().ToArray());
    }

    [Fact]
    public void AFlash_IsClearedASecondTimeInCaseTheFirstClearOvertookIt()
    {
        ScenePresence presence = Start();
        Preset("thunderstorm");

        UntilFlash(presence);
        for (int i = 0; i < 50; i++)
            Frame();

        Assert.Equal(2, Pushes(presence).Count(m => !IsFlash(m)));
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("overcast")]
    [InlineData("rain")]
    [InlineData("snow")]
    [InlineData("desert")]
    [InlineData("fog")]
    public void OtherPresets_HaveNoFlash(string preset)
    {
        ScenePresence presence = Start();
        Preset(preset);

        Frame(60_000);
        Frame(60_000);
        for (int i = 0; i < 100; i++)
            Frame();

        Assert.Empty(Pushes(presence));
    }

    [Theory]
    [InlineData("off")]
    [InlineData("rain")]
    [InlineData("script")]
    public void EndingTheStormDuringAFlash_TakesTheFlashAwayAndNoneFollows(string next)
    {
        ScenePresence presence = Start();
        Preset("thunderstorm");
        UntilFlash(presence);

        if (next == "off")
            Assert.True(_env.ClearWeatherOverlay(_owner, 0));
        else if (next == "rain")
            Assert.True(_env.SetWeatherPreset(_owner, "rain", 0));
        else
        {
            Assert.True(WeatherPresets.TryGet("thunderstorm", out ViewerEnvironment sky));
            Assert.True(_env.SetWeatherOverlay(_owner, sky, 0));
        }
        Frame(200);
        AssertCleared(presence);

        int flashes = Pushes(presence).Count(IsFlash);
        for (int i = 0; i < 700; i++)
            Frame();

        AssertCleared(presence);
        Assert.Equal(flashes, Pushes(presence).Count(IsFlash));
    }

    [Fact]
    public void WithWeatherDisabled_NothingFlashes()
    {
        ScenePresence presence = Start(enabled: false);
        Preset("thunderstorm");

        for (int i = 0; i < 700; i++)
            Frame();

        Assert.Empty(Pushes(presence));
    }

    [Fact]
    public void WithLightningOff_TheStormThundersWithoutFlashes()
    {
        var seen = new Seen(Start(weather => weather.Set("lightning", "false")));
        Preset("thunderstorm");

        Run(120_000, seen);

        Assert.NotEmpty(seen.Thunders);
        Assert.Empty(Pushes(seen.Presence));
    }

    [Fact]
    public void Flashes_LeaveTheSavedPresetAsItWas()
    {
        var seen = new Seen(Start());
        Preset("thunderstorm");
        string saved = _scene.GetExtraSetting("weather_preset");

        Run(120_000, seen);

        Assert.NotEmpty(seen.Flashes);
        Assert.Equal(saved, _scene.GetExtraSetting("weather_preset"));
    }

    [Fact]
    public void AnAvatarArrivingBetweenAFlashAndItsThunder_GetsNeitherAndThenBoth()
    {
        ScenePresence first = Start();
        Preset("thunderstorm");
        UntilFlash(first);

        var late = new Seen(SceneHelpers.AddScenePresence(_scene, UUID.Random()));
        Run(3400, late);

        Assert.Empty(late.Thunders);
        Assert.Empty(late.Flashes);

        Run(60_000, late);

        Assert.NotEmpty(late.Thunders);
        Assert.True(late.Flashes[0].At < late.Thunders[0].At);
    }

    [Fact]
    public void AnAvatarLeavingDuringAFlash_HasItTakenAway()
    {
        ScenePresence presence = Start();
        Preset("thunderstorm");
        UntilFlash(presence);

        _scene.EventManager.TriggerOnMakeChildAgent(presence);

        AssertCleared(presence);
    }

    [Fact]
    public void AnAvatarGivenItsOwnSky_IsNotFlashed()
    {
        var seen = new Seen(Start());
        Assert.True(WeatherPresets.TryGet("desert", out ViewerEnvironment own));
        seen.Presence.Environment = own;
        Preset("thunderstorm");

        Run(120_000, seen);

        Assert.NotEmpty(seen.Thunders);
        Assert.Empty(Pushes(seen.Presence));
    }
}
