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
using OpenSim.Framework;
using OpenSim.Region.CoreModules.World.Estate;
using OpenSim.Region.CoreModules.World.Land;
using OpenSim.Region.CoreModules.World.LightShare;
using OpenSim.Region.Framework.Interfaces;
using OpenSim.Region.Framework.Scenes;
using OpenSim.Tests.Common;
using Xunit;

namespace OpenSim.Region.CoreModules.Tests.World.LightShare;

/// <summary>
/// Rain and snow falling around each avatar: a particle system the avatar's own viewer draws, so no object is in the
/// region, nothing is saved, and nobody else's viewer is sent it.
/// </summary>
public class WeatherFallTests : OpenSimTestCase
{
    /// <summary>A wind module whose wind is the same everywhere; it answers what a script's llWind gets (WindSpeed).</summary>
    private class FlatWind : DispatchProxy
    {
        public Vector3 Wind;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == "WindSpeed")
                return Wind;
            Type result = targetMethod.ReturnType;
            return result == typeof(void) || !result.IsValueType ? null : Activator.CreateInstance(result);
        }
    }

    private const long Step = 250;

    private readonly UUID _owner = UUID.Random();
    private readonly SceneHelpers _helpers = new();
    private readonly UUID _regionId = UUID.Random();
    private long _now = 1_000_000;

    private TestScene _scene = null!;
    private EnvironmentModule _env = null!;
    private FlatWind? _wind;

    private ScenePresence Start(Action<IConfig>? weather = null, bool enabled = true, Vector3? wind = null)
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

    private void Frame(long ms = Step)
    {
        _now += ms;
        _scene.EventManager.TriggerOnFrame();
    }

    private void Preset(string name)
    {
        Assert.True(_env.SetWeatherPreset(_owner, name, 0));
        Frame();
    }

    private static Primitive.ParticleSystem Particles(ScenePresence presence)
    {
        byte[]? bytes = presence.OwnViewerParticles;
        Assert.NotNull(bytes);
        return new Primitive.ParticleSystem(bytes, 0);
    }

    /// <summary>How many particles the viewer keeps alive at once for this system.</summary>
    private static double Alive(Primitive.ParticleSystem system)
        => system.BurstPartCount * system.PartMaxAge / system.BurstRate;

    [Theory]
    [InlineData("rain")]
    [InlineData("thunderstorm")]
    [InlineData("snow")]
    public void Preset_WithPrecipitation_GivesTheAvatarAParticleSystem(string name)
    {
        ScenePresence presence = Start();

        Preset(name);

        Primitive.ParticleSystem system = Particles(presence);
        Assert.Equal(Primitive.ParticleSystem.SourcePattern.AngleCone, system.Pattern);
        Assert.True(system.PartAcceleration.Z < 0f, "it falls");
        Assert.True(system.BurstRadius > 5f, "it starts above the avatar, not at it");
        Assert.True(Alive(system) > 20, "something to see");
        Assert.NotEmpty(Client(presence).FullUpdates.Where(u => u.Entity == presence && u.OwnViewerParticles is not null));
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("overcast")]
    [InlineData("desert")]
    [InlineData("fog")]
    public void Preset_WithoutPrecipitation_ShowsNothing(string name)
    {
        ScenePresence presence = Start();

        Preset(name);

        Assert.Null(presence.OwnViewerParticles);
    }

    [Fact]
    public void Thunderstorm_IsPlainlyHeavierThanRain_InCountSpeedAndStreakLength()
    {
        ScenePresence presence = Start();
        Preset("rain");
        Primitive.ParticleSystem rain = Particles(presence);

        Preset("thunderstorm");
        Primitive.ParticleSystem storm = Particles(presence);

        Assert.True(Alive(storm) > Alive(rain) * 1.5, $"storm {Alive(storm)} rain {Alive(rain)}");
        Assert.True(storm.PartStartScaleY > rain.PartStartScaleY, "its streaks are longer");
        Assert.True(-storm.PartAcceleration.Z > -rain.PartAcceleration.Z * 1.3f, "it falls faster");
    }

    [Theory]
    [InlineData("rain", 0.03f, 0.1f, 0.5f, 1.5f, 1500, 2000)]
    [InlineData("thunderstorm", 0.03f, 0.1f, 0.75f, 2f, 2700, 3000)]
    [InlineData("snow", 0.1f, 0.25f, 0.1f, 0.25f, 1700, 1900)]
    public void EachParticle_IsOneStreakOrOneFlake_KeepingItsSizeAndColour(string name, float widthLow, float widthHigh, float lengthLow, float lengthHigh, int fewest, int most)
    {
        ScenePresence presence = Start();

        Preset(name);

        // One particle is one streak of rain or one flake of snow, drawn with the viewer's own default particle, at
        // a size and colour that do not change over its life. The viewer takes up to 4 m for a scale (MAX_PART_SCALE
        // in llpartdata.cpp). The count alive is what the cap allows: a share of the default cap of 3000.
        Primitive.ParticleSystem system = Particles(presence);
        Assert.Equal(system.PartStartScaleX, system.PartEndScaleX);
        Assert.Equal(system.PartStartScaleY, system.PartEndScaleY);
        Assert.InRange(system.PartStartScaleX, widthLow, widthHigh);
        Assert.InRange(system.PartStartScaleY, lengthLow, lengthHigh);
        Assert.Equal(system.PartStartColor, system.PartEndColor);
        Assert.Equal(0u, Flags(presence) & (InterpScale | InterpColor));
        Assert.InRange(Alive(system), fewest, most);
    }

    /// <summary>
    /// When each clump of a system reaches the ground, as the viewer releases them: PerBurst of them every BurstRate,
    /// each along a direction picked evenly in the cone, a start speed between the two limits along it.
    /// </summary>
    private static List<double> ArrivalTimes(Primitive.ParticleSystem system, double seconds)
    {
        var random = new Random(11);
        var arrivals = new List<double>();
        double a = system.PartAcceleration.Z;
        for (double release = 0; release < seconds; release += system.BurstRate)
        {
            for (int i = 0; i < system.BurstPartCount; i++)
            {
                double theta = system.InnerAngle + random.NextDouble() * (system.OuterAngle - system.InnerAngle);
                double speed = system.BurstSpeedMin + random.NextDouble() * (system.BurstSpeedMax - system.BurstSpeedMin);
                double above = system.BurstRadius * Math.Cos(theta) + FeetBelow, vz = speed * Math.Cos(theta);
                double t = (-vz - Math.Sqrt(vz * vz - 2 * a * above)) / a;
                arrivals.Add(release + t);
            }
        }
        return arrivals;
    }

    [Theory]
    [InlineData("rain")]
    [InlineData("thunderstorm")]
    [InlineData("snow")]
    public void TheParticles_AreReleasedSteadily_AtTheShortestIntervalTheViewerAllows(string name)
    {
        ScenePresence presence = Start();

        Preset(name);

        // A batch every eighth of a second showed as flat waves. Now a small burst at the shortest interval the viewer
        // allows (it refuses bursts closer than 0.01 s; the block counts in 1/256 s), or less often for a thin fall.
        Primitive.ParticleSystem system = Particles(presence);
        Assert.True(system.BurstPartCount >= 1 && system.BurstPartCount <= 32, $"{name}: {system.BurstPartCount} per burst");
        Assert.True(system.BurstRate <= 1f / 32f, $"{name}: a burst every {system.BurstRate} s");
    }

    [Theory]
    [InlineData("rain")]
    [InlineData("thunderstorm")]
    [InlineData("snow")]
    public void TheArrivalsAtTheGround_AreSpreadEvenlyInTime(string name)
    {
        ScenePresence presence = Start();
        Preset(name);
        Primitive.ParticleSystem system = Particles(presence);
        double age = system.PartMaxAge;

        // Once the first clumps have landed, count the arrivals in equal slices of time, each slice wide enough for about
        // 300 of them. Clumps released at even steps and delayed by a random start height and speed land like a steady
        // random stream, so a slice may differ from the mean by chance (its square root, as for any count) and by no more
        // than four times that; a wave would put a slice far above and its neighbours far below.
        double from = age * 2;
        List<double> arrivals = ArrivalTimes(system, from + age * 2 + 600).Where(t => t >= from).ToList();
        double rate = system.BurstPartCount / system.BurstRate;
        double slice = Math.Ceiling(300 / rate);
        int slices = (int)(500 / slice);
        var counts = new int[slices];
        foreach (double t in arrivals)
        {
            int n = (int)((t - from) / slice);
            if (n < slices)
                counts[n]++;
        }
        double mean = rate * slice;
        Assert.True(counts.All(n => Math.Abs(n - mean) <= 4 * Math.Sqrt(mean)),
            $"{name}: arrivals in {slice} s slices (mean {mean:F0}): {string.Join(" ", counts)}");
        // And no instant of its own: in one frame at 60 frames a second, the mean plus six times its square root.
        var frames = new Dictionary<int, int>();
        foreach (double t in arrivals.Where(t => t < from + 500))
            frames[(int)(t * 60)] = frames.GetValueOrDefault((int)(t * 60)) + 1;
        double perFrame = rate / 60;
        Assert.True(frames.Values.Max() <= perFrame + 6 * Math.Sqrt(perFrame) + 2, $"{name}: {frames.Values.Max()} in one frame, mean {perFrame:F1}");
    }

    [Theory]
    [InlineData("rain")]
    [InlineData("thunderstorm")]
    [InlineData("snow")]
    public void TheParticle_CarriesNoPicture_SoTheViewerUsesItsOwnDefaultParticle(string name)
    {
        ScenePresence presence = Start();

        Preset(name);

        Assert.Equal(UUID.Zero, Particles(presence).Texture);
    }

    [Fact]
    public void ATextureSetting_IsNoLongerRead_SoNoPictureIsAsked()
    {
        ScenePresence presence = Start(c => { c.Set("texture_rain", UUID.Random().ToString()); c.Set("texture_snow", UUID.Random().ToString()); });

        Preset("rain");
        Assert.Equal(UUID.Zero, Particles(presence).Texture);
        Preset("snow");
        Assert.Equal(UUID.Zero, Particles(presence).Texture);
    }

    [Fact]
    public void Off_TakesTheParticlesAway()
    {
        ScenePresence presence = Start();
        Preset("rain");
        Assert.NotNull(presence.OwnViewerParticles);

        Assert.True(_env.ClearWeatherOverlay(_owner, 0));
        Frame();

        Assert.Null(presence.OwnViewerParticles);
        Assert.Null(Client(presence).FullUpdates[^1].OwnViewerParticles);
    }

    [Fact]
    public void SwitchingToADryPreset_TakesTheParticlesAway()
    {
        ScenePresence presence = Start();
        Preset("snow");

        Preset("fog");

        Assert.Null(presence.OwnViewerParticles);
    }

    [Fact]
    public void AnAvatarWhoArrivesLater_IsSentTheParticles()
    {
        ScenePresence first = Start();
        Preset("rain");

        ScenePresence late = SceneHelpers.AddScenePresence(_scene, UUID.Random());
        Frame();

        Assert.NotNull(late.OwnViewerParticles);
        Assert.NotEmpty(Client(late).FullUpdates.Where(u => u.Entity == late && u.OwnViewerParticles is not null));
        Assert.NotNull(first.OwnViewerParticles);
    }

    [Fact]
    public void AnAvatarWhoLeaves_IsToldToStop()
    {
        ScenePresence presence = Start();
        Preset("rain");

        _scene.EventManager.TriggerOnMakeChildAgent(presence);

        Assert.Null(presence.OwnViewerParticles);
        Assert.Null(Client(presence).FullUpdates[^1].OwnViewerParticles);
    }

    [Fact]
    public void NothingIsResentWhileNothingChanges()
    {
        ScenePresence presence = Start();
        Preset("rain");
        int sent = Client(presence).FullUpdates.Count;

        for (int i = 0; i < 40; i++)
            Frame();

        Assert.Equal(sent, Client(presence).FullUpdates.Count);
    }

    /// <summary>The slant of the fall from straight down: the sideways acceleration over the fall's, as a tangent.</summary>
    private static double Slant(Primitive.ParticleSystem system)
        => Math.Sqrt(system.PartAcceleration.X * system.PartAcceleration.X + system.PartAcceleration.Y * system.PartAcceleration.Y)
            / Math.Abs(system.PartAcceleration.Z);

    [Fact]
    public void Rain_LeansSlightly_TowardsTheWindAtTheAvatar()
    {
        ScenePresence presence = Start(wind: new Vector3(6f, 0f, 0f));
        Preset("rain");

        Primitive.ParticleSystem rain = Particles(presence);

        Assert.True(rain.PartAcceleration.X > 0.2f, $"x {rain.PartAcceleration.X}");
        Assert.InRange(rain.PartAcceleration.Y, -0.01f, 0.01f);
        Assert.InRange(Slant(rain), 0.03, 0.3);
    }

    [Fact]
    public void Thunderstorm_LeansStrongly_FollowingTheGusts()
    {
        ScenePresence presence = Start(wind: new Vector3(8f, 0f, 0f));
        Preset("thunderstorm");
        double lull = Slant(Particles(presence));

        _wind!.Wind = new Vector3(20f, 0f, 0f);
        for (int i = 0; i < 20; i++)
            Frame();
        double gust = Slant(Particles(presence));

        Assert.InRange(lull, 0.03, 0.1);
        Assert.InRange(gust, lull + 0.03, 0.1001); // the most the landings can lean and stay centred on the avatar
        Assert.True(Particles(presence).PartAcceleration.X > 0f, "downwind");
    }

    [Fact]
    public void ARainAndAStorm_InTheSameWind_LeanByTheStormsStrongerAmount()
    {
        ScenePresence presence = Start(wind: new Vector3(14f, 0f, 0f));
        Preset("rain");
        double rain = Slant(Particles(presence));
        Preset("thunderstorm");
        double storm = Slant(Particles(presence));

        Assert.True(storm > rain * 1.3, $"rain {rain} storm {storm}");
    }

    [Fact]
    public void Snow_StaysNearlyVertical_EvenInAStrongWind()
    {
        ScenePresence presence = Start(wind: new Vector3(2f, 0f, 0f));
        Preset("snow");
        Assert.InRange(Slant(Particles(presence)), 0.01, 0.04);

        _wind!.Wind = new Vector3(0f, -25f, 0f);
        for (int i = 0; i < 20; i++)
            Frame();

        Primitive.ParticleSystem snow = Particles(presence);
        Assert.True(snow.PartAcceleration.Y < 0f, "downwind");
        Assert.InRange(Slant(snow), 0.045, 0.07);
    }

    [Fact]
    public void TheLean_FollowsTheDirectionOfTheWind()
    {
        ScenePresence presence = Start(wind: new Vector3(-8f, 6f, 0f));
        Preset("thunderstorm");

        Primitive.ParticleSystem system = Particles(presence);

        Assert.True(system.PartAcceleration.X < 0f && system.PartAcceleration.Y > 0f);
        double wanted = Math.Atan2(6.0, -8.0), got = Math.Atan2(system.PartAcceleration.Y, system.PartAcceleration.X);
        Assert.InRange(Math.Abs(wanted - got), 0, 0.12); // within about 7 degrees, which is what rounding allows
    }

    [Fact]
    public void TheWind_IsReadWhereTheAvatarStands_LikeAScriptsLlWind()
    {
        // The wind module's WindSpeed(x, y, z) is what llWind returns; a module that answers only the position form
        // would give the fall a different wind from the scripts' and the sound's.
        ScenePresence presence = Start(wind: new Vector3(6f, 0f, 0f));
        Preset("rain");

        Assert.True(Particles(presence).PartAcceleration.X > 0f);
    }

    [Fact]
    public void AChangeOfWind_BendsTheFallAgain()
    {
        ScenePresence presence = Start(wind: new Vector3(0f, 0f, 0f));
        Preset("snow");
        Assert.InRange(Particles(presence).PartAcceleration.Y, -0.001f, 0.001f);
        int sent = Client(presence).FullUpdates.Count;

        _wind!.Wind = new Vector3(0f, -10f, 0f);
        for (int i = 0; i < 20; i++)
            Frame();

        Assert.True(Particles(presence).PartAcceleration.Y < -0.01f); // snow leans at most 0.0156
        Assert.True(Client(presence).FullUpdates.Count > sent);
    }

    [Fact]
    public void NoWindModule_StillFallsStraight()
    {
        ScenePresence presence = Start();
        Preset("rain");

        Primitive.ParticleSystem system = Particles(presence);

        Assert.Equal(0f, system.PartAcceleration.X);
        Assert.Equal(0f, system.PartAcceleration.Y);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(150)]
    [InlineData(1)]
    public void TheCap_BoundsTheParticlesOfEachAvatar(int cap)
    {
        ScenePresence presence = Start(weather => weather.Set("precipitation_max_particles", cap.ToString()));

        foreach (string name in new[] { "rain", "thunderstorm", "snow" })
        {
            Preset(name);
            Primitive.ParticleSystem system = Particles(presence);
            Assert.InRange(Alive(system), 0.5, cap * 1.1);
        }
    }

    [Fact]
    public void TheDefaultCap_IsThreeThousand_AndAStormKeepsAlmostAllOfIt()
    {
        ScenePresence presence = Start();
        Preset("thunderstorm");

        // The viewer thins new particles above 90% of its 4096 (3686), so one avatar's fall at most 3000 leaves about
        // 680 under that point for the ordinary particles of a region.
        Assert.InRange(Alive(Particles(presence)), 3000 * 0.9, 3000);
        Assert.True(4096 * 0.9 - 3000 >= 600);
    }

    [Theory]
    [InlineData(3000)]
    [InlineData(2500)]
    [InlineData(1000)]
    [InlineData(400)]
    public void Thunderstorm_FallsHeavierThanRain_AtEveryCap(int cap)
    {
        ScenePresence presence = Start(c => c.Set("precipitation_max_particles", cap.ToString()));
        Preset("rain");
        Primitive.ParticleSystem rain = Particles(presence);

        Preset("thunderstorm");
        Primitive.ParticleSystem storm = Particles(presence);

        Assert.True(Alive(storm) > Alive(rain) * 1.5, $"cap {cap}: storm {Alive(storm)} rain {Alive(rain)}");
    }

    [Fact]
    public void ACapOfZero_ShowsNothing()
    {
        ScenePresence presence = Start(weather => weather.Set("precipitation_max_particles", "0"));

        Preset("rain");

        Assert.Null(presence.OwnViewerParticles);
    }

    [Fact]
    public void PrecipitationOff_ShowsNothing_ButTheSoundStillPlays()
    {
        ScenePresence presence = Start(weather => weather.Set("precipitation", "false"));

        Preset("rain");

        Assert.Null(presence.OwnViewerParticles);
        Assert.Empty(Client(presence).FullUpdates.Where(u => u.OwnViewerParticles is not null));
        Assert.NotEmpty(Client(presence).AttachedSounds);
    }

    [Fact]
    public void WeatherDisabled_ShowsNothing()
    {
        ScenePresence presence = Start(enabled: false);

        _env.SetWeatherPreset(_owner, "rain", 0); // the sky shows as before; only the sound and the fall are off
        Frame();

        Assert.Null(presence.OwnViewerParticles);
    }

    [Fact]
    public void ASkyOfTheScriptsOwn_EndsThePrecipitation()
    {
        ScenePresence presence = Start();
        Preset("rain");

        Assert.True(_env.ClearWeatherOverlay(_owner, 0));
        Frame();

        Assert.Null(presence.OwnViewerParticles);
    }

    [Fact]
    public void ARestart_ShowsASavedPreset_AndOtherwiseNothing()
    {
        Start();
        Preset("snow");

        ScenePresence again = Start();
        Frame();
        Assert.NotNull(again.OwnViewerParticles);

        Assert.True(_env.ClearWeatherOverlay(_owner, 0));
        ScenePresence last = Start();
        Frame();
        Assert.Null(last.OwnViewerParticles);
    }

    // The viewer's particle flags (the LSL PSYS_PART_ values).
    private const uint InterpColor = 1, InterpScale = 2, Wind = 8, FollowVelocity = 32, Emissive = 256;

    /// <summary>
    /// The particle data flags as the viewer reads them: a U32 at the start of the particle part of the block, which
    /// ends with the age (2 bytes), two colours (8) and two scales (4). The library's reader takes only a byte of them.
    /// </summary>
    private static uint Flags(ScenePresence presence)
    {
        byte[] bytes = presence.OwnViewerParticles!;
        return Utils.BytesToUInt(bytes, bytes.Length - 18);
    }

    /// <summary>The tallest avatar's feet below the avatar's position, which is where the particles are placed from.</summary>
    private const double FeetBelow = 1.2;
    private const double MetresBelowTheFeet = 1.0;
    /// <summary>The viewer steps its particles by at most this long (LLViewerPartSim::updateSimulation clamps dt to 0.1 s).</summary>
    private const double ViewerStep = 0.1;

    /// <summary>
    /// How far below its source a particle of this system is after its whole life, as the viewer steps it at its
    /// slowest rate: position first, then velocity, from a start speed of zero. A particle with the wind flag also
    /// loses a tenth of its speed each second to the region wind (LLViewerPartGroup::updateParticles).
    /// </summary>
    private static double LowestPoint(Primitive.ParticleSystem system, uint flags, out double highestStart)
    {
        // A cone starts on a cap of a sphere; a sphere starts as high as its radius, and a particle sent upwards
        // starts with the burst speed at most (straight up, for the clump that starts highest).
        bool sphere = system.Pattern == Primitive.ParticleSystem.SourcePattern.Explode;
        highestStart = sphere ? system.BurstRadius : system.BurstRadius * Math.Cos(system.InnerAngle);
        bool wind = (flags & Wind) != 0;
        double z = highestStart, speed = system.BurstSpeedMax; // the worst case is a start speed straight up
        for (int step = 0; step < (int)Math.Floor(system.PartMaxAge / ViewerStep); step++)
        {
            z += speed * ViewerStep;
            speed = (wind ? speed * (1 - 0.1 * ViewerStep) : speed) + system.PartAcceleration.Z * ViewerStep;
        }
        return -z;
    }

    [Theory]
    [InlineData("rain", 3000)]
    [InlineData("thunderstorm", 3000)]
    [InlineData("snow", 3000)]
    [InlineData("rain", 2500)]
    [InlineData("thunderstorm", 2500)]
    [InlineData("snow", 2500)]
    [InlineData("rain", 4096)]
    [InlineData("thunderstorm", 4096)]
    [InlineData("snow", 4096)]
    [InlineData("rain", 400)]
    [InlineData("thunderstorm", 400)]
    [InlineData("snow", 400)]
    [InlineData("rain", 150)]
    [InlineData("thunderstorm", 60)]
    [InlineData("snow", 100)]
    public void EveryParticle_ReachesAtLeastAMetreBelowTheAvatarsFeet(string name, int cap)
    {
        ScenePresence presence = Start(c => c.Set("precipitation_max_particles", cap.ToString()));

        Preset(name);

        Primitive.ParticleSystem system = Particles(presence);
        double below = LowestPoint(system, Flags(presence), out double start);
        Assert.True(start > 0, "it starts above the source");
        Assert.True(below >= FeetBelow + MetresBelowTheFeet,
            $"{name}: starts {start:F1} m up, ends {below:F1} m below the source, needs {FeetBelow + MetresBelowTheFeet:F1}");
    }

    [Theory]
    [InlineData("rain")]
    [InlineData("thunderstorm")]
    [InlineData("snow")]
    public void TheParticleSystem_KeepsToTheViewersLimits(string name)
    {
        ScenePresence presence = Start();

        Preset(name);

        // LLPartData and LLPartSysData in the viewer's llpartdata.h/.cpp: age 0 to 30 s, acceleration within 100,
        // scale at most 4, burst radius at most 50, bursts not closer than 0.01 s, a legacy block of at most 255 bytes.
        byte[] bytes = presence.OwnViewerParticles!;
        Primitive.ParticleSystem system = new(bytes, 0);
        Assert.InRange(system.PartMaxAge, 0.1f, 30f);
        Assert.InRange(Math.Abs(system.PartAcceleration.Z), 0f, 100f);
        Assert.InRange(Math.Abs(system.PartAcceleration.X), 0f, 100f);
        Assert.InRange(Math.Abs(system.PartAcceleration.Y), 0f, 100f);
        Assert.True(system.PartStartScaleX <= 4f && system.PartStartScaleY <= 4f);
        Assert.InRange(system.BurstRadius, 0f, 50f);
        Assert.True(system.BurstRate >= 0.01f);
        Assert.True(bytes.Length <= 255);
        Assert.InRange(Alive(system), 1, 3000 * 1.01); // the default cap of one avatar
    }

    [Theory]
    [InlineData("rain")]
    [InlineData("thunderstorm")]
    public void RainStreaks_AreLightGreyWhite_LitBySkyAndAlongTheFall(string name)
    {
        ScenePresence presence = Start();

        Preset(name);

        Primitive.ParticleSystem system = Particles(presence);
        uint flags = Flags(presence);
        Assert.True((flags & FollowVelocity) != 0, $"flags {flags}"); // the streak lies along the fall
        Assert.True((flags & Emissive) == 0, $"flags {flags}");       // lit by the sky like anything else: it does not glow
        Color4 c = system.PartEndColor;
        float spread = Math.Max(c.R, Math.Max(c.G, c.B)) - Math.Min(c.R, Math.Min(c.G, c.B));
        Assert.True(c.R >= 0.85f && c.G >= 0.85f && c.B >= 0.9f && spread <= 0.1f, $"colour {c}");
        Assert.InRange(c.A, 0.6f, 0.7f);
        Assert.Equal(0.0625f, system.PartStartScaleX);
    }

    [Theory]
    [InlineData("rain")]
    [InlineData("thunderstorm")]
    [InlineData("snow")]
    public void EachParticle_FallsAlongTheWind_WithNoStartSpeedAndNoSwirl(string name)
    {
        ScenePresence presence = Start();

        Preset(name);

        // The direction of the fall is the acceleration's: no start speed along the cone, so every streak of a system
        // lies the same way and the only differences are where it starts.
        Primitive.ParticleSystem system = Particles(presence);
        Assert.Equal(Primitive.ParticleSystem.SourcePattern.AngleCone, system.Pattern);
        Assert.Equal(0f, system.BurstSpeedMin);
        Assert.Equal(0f, system.BurstSpeedMax);
    }

    /// <summary>
    /// Where the particles of a system reach the ground, as the viewer places them (LLViewerPartSourceScript::update:
    /// a direction between the cone's two angles, a start BurstRadius along it, a speed between the two limits along it) and
    /// the fall carries them, without wind. The share of the landings in each 5 m ring round the avatar, and the farthest.
    /// </summary>
    private static double[] LandingShares(Primitive.ParticleSystem system, out double farthest, double[]? edges = null)
    {
        edges ??= [0, 5, 10, 15.5];
        const int samples = 400_000;
        var random = new Random(7);
        double[] counts = new double[edges.Length - 1];
        farthest = 0;
        double a = system.PartAcceleration.Z;
        int landed = 0;
        for (int i = 0; i < samples; i++)
        {
            // A cone: the angle from straight up is picked evenly between the two angles, the side evenly round.
            double theta = system.InnerAngle + random.NextDouble() * (system.OuterAngle - system.InnerAngle);
            double azimuth = random.NextDouble() * 2 * Math.PI;
            double dx = Math.Sin(theta) * Math.Cos(azimuth), dy = Math.Sin(theta) * Math.Sin(azimuth), dz = Math.Cos(theta);

            double speed = system.BurstSpeedMin + random.NextDouble() * (system.BurstSpeedMax - system.BurstSpeedMin);
            double z0 = system.BurstRadius * dz, vz = speed * dz;
            double above = z0 + FeetBelow;
            if (above < 0)
                continue; // starts below the ground
            double t = (-vz - Math.Sqrt(vz * vz - 2 * a * above)) / a;
            if (t > system.PartMaxAge)
                continue; // dies in the air
            double r = (system.BurstRadius + speed * t) * Math.Sqrt(dx * dx + dy * dy);
            farthest = Math.Max(farthest, r);
            landed++;
            for (int ring = 0; ring < counts.Length; ring++)
            {
                if (r >= edges[ring] && r < edges[ring + 1])
                    counts[ring]++;
            }
        }
        for (int ring = 0; ring < counts.Length; ring++)
            counts[ring] /= landed;
        return counts;
    }

    /// <summary>The reach of each preset along the ground, as the particles land with no wind (metres): a little under the start radius.</summary>
    private static (double Low, double High) Reach(string name) => name == "snow" ? (8.0, 9.0) : (13.5, 15.5);

    [Theory]
    [InlineData("rain")]
    [InlineData("thunderstorm")]
    [InlineData("snow")]
    public void TheParticles_ComeDownAtEveryDistanceOutToTheReach_CloseOnesIncluded(string name)
    {
        ScenePresence presence = Start();

        Preset(name);

        // Reach is distance along the ground. Every third of it gets landings, and the thinning outwards is only that of
        // a ring's growing area: the outermost third is at least an eighth as thick, per square metre, as the innermost.
        Primitive.ParticleSystem system = Particles(presence);
        (double low, double high) = Reach(name);
        double[] edges = [0, high / 3, 2 * high / 3, high + 0.5];
        double[] share = LandingShares(system, out double farthest, edges);
        Assert.InRange(farthest, low, high);
        Assert.True(share.Min() >= 0.15, $"{name}: share of landings by third of the reach {string.Join(", ", share.Select(d => d.ToString("G3")))}");
        double innerDensity = share[0] / (edges[1] * edges[1]);
        double outerDensity = share[2] / (edges[3] * edges[3] - edges[2] * edges[2]);
        Assert.True(outerDensity >= innerDensity / 8, $"{name}: per square metre {innerDensity:G3} inside, {outerDensity:G3} outside");
    }

    [Theory]
    [InlineData("rain", 13.5, 17.0, 0.85)]
    [InlineData("thunderstorm", 13.5, 17.0, 0.85)]
    [InlineData("snow", 9.0, 10.5, 0.5)] // snow starts no higher than a slow fall allows
    public void TheFall_IsWideNotTall_StartingOnlyAsHighAsItNeeds(string name, double lowest, double highest, double wide)
    {
        ScenePresence presence = Start();

        Preset(name);

        // The tallest start above the ground, and the reach along it: the fall reaches about as far as it starts high, not
        // a half or a third of that as a cone of a narrow angle does.
        Primitive.ParticleSystem system = Particles(presence);
        double tallest = system.BurstRadius * Math.Cos(system.InnerAngle) + FeetBelow;
        LandingShares(system, out double farthest);
        Assert.InRange(tallest, lowest, highest);
        Assert.True(farthest >= wide * tallest - 1, $"{name}: starts {tallest:F1} m up, reaches {farthest:F1} m");
    }

    [Fact]
    public void TheSnow_KeepsTheDensityOfATenMetreFall_OverAsWideAPatchAsASlowFallAllows()
    {
        ScenePresence presence = Start();

        Preset("snow");

        // A fall of about 2460 flakes over a reach of 9.9 m has 8 flakes per square metre of ground and reads as snow. A
        // flake that falls slowly cannot start high, and a start at rest reaches no farther than it starts high, so the
        // patch is as wide as the start height (8.5 m) and the count that gives that density is under the cap.
        Primitive.ParticleSystem system = Particles(presence);
        LandingShares(system, out double farthest);
        double density = Alive(system) / (Math.PI * farthest * farthest);
        Assert.True(Alive(system) <= 3000 * 1.001);
        Assert.InRange(density, 7.5, 9.0);
        Assert.InRange(farthest, 8.4, 8.6);
    }

    [Fact]
    public void TheSnow_TakesAboutSevenSecondsFromTheTop_AndLandsNoFasterThanTwoAndAHalfMetresASecond()
    {
        ScenePresence presence = Start();

        Preset("snow");

        // From rest, a flake that falls h metres at acceleration a takes sqrt(2h/a) s and lands at sqrt(2ha) m/s. Flakes
        // start at every height from the top down to the avatar's own level, evenly through the cone.
        Primitive.ParticleSystem system = Particles(presence);
        double a = -system.PartAcceleration.Z;
        double top = system.BurstRadius * Math.Cos(system.InnerAngle) + FeetBelow;
        double seconds = Math.Sqrt(2 * top / a), speed = Math.Sqrt(2 * top * a);
        Assert.InRange(seconds, 6.0, 8.0);
        Assert.True(speed <= 2.55, $"lands at {speed:F2} m/s");
        double[] thirds = new double[3];
        const int steps = 3000;
        for (int i = 0; i < steps; i++)
        {
            double theta = system.InnerAngle + (system.OuterAngle - system.InnerAngle) * (i + 0.5) / steps;
            double height = system.BurstRadius * Math.Cos(theta);
            thirds[Math.Min(2, (int)(3 * height / system.BurstRadius))]++;
        }
        Assert.True(thirds.All(t => t / steps >= 0.1), $"starts by third of the height: {string.Join(", ", thirds)}");
        Assert.True(system.PartMaxAge >= seconds && system.PartMaxAge <= 11f, $"age {system.PartMaxAge}");
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(6f)]
    public void RainAndThunderstorm_KeepTheirValues_WhateverTheSnowDoes(float windSpeed)
    {
        ScenePresence presence = Start(wind: new Vector3(windSpeed, 0f, 0f));

        Preset("rain");
        Primitive.ParticleSystem rain = Particles(presence);
        Preset("thunderstorm");
        Primitive.ParticleSystem storm = Particles(presence);

        // The values of the build before the snow was slowed (radius, cone, acceleration, size, count and release).
        Assert.Equal((15f, 1.3125f, -8f, 0.0625f, 0.875f), (rain.BurstRadius, rain.OuterAngle, rain.PartAcceleration.Z, rain.PartStartScaleX, rain.PartStartScaleY));
        Assert.Equal((15f, 1.3125f, -12f, 0.0625f, 1.125f), (storm.BurstRadius, storm.OuterAngle, storm.PartAcceleration.Z, storm.PartStartScaleX, storm.PartStartScaleY));
        Assert.Equal(RainAge, rain.PartMaxAge);
        Assert.Equal(StormAge, storm.PartMaxAge);
        Assert.Equal((RainBurst, RainRate), (rain.BurstPartCount, rain.BurstRate));
        Assert.Equal((StormBurst, StormRate), (storm.BurstPartCount, storm.BurstRate));
        Assert.Equal(RainAlive, Alive(rain), 0.5);
        Assert.Equal(StormAlive, Alive(storm), 0.5);
        float leanRain = windSpeed == 0f ? 0f : RainLean, leanStorm = windSpeed == 0f ? 0f : StormLean;
        Assert.Equal(leanRain, rain.PartAcceleration.X);
        Assert.Equal(leanStorm, storm.PartAcceleration.X);
    }

    /// <summary>
    /// Where the particles of a system come down on the ground as the wind carries them (a start at rest, so the sideways
    /// acceleration moves a particle by half of it over the fall time), measured along the direction of the lean: how far
    /// the farthest landing is downwind and upwind, and the mean landing position along it. The side is picked evenly round.
    /// </summary>
    private static void Landings(Primitive.ParticleSystem system, out double downwind, out double upwind, out double mean)
    {
        double ax = system.PartAcceleration.X, ay = system.PartAcceleration.Y, a = system.PartAcceleration.Z;
        double size = Math.Sqrt(ax * ax + ay * ay);
        const int steps = 2000;
        downwind = upwind = 0;
        double sum = 0;
        for (int i = 0; i <= steps; i++)
        {
            double theta = system.InnerAngle + (system.OuterAngle - system.InnerAngle) * i / steps;
            double above = system.BurstRadius * Math.Cos(theta) + FeetBelow;
            double t2 = -2 * above / a; // the fall time squared
            double sideways = 0.5 * size * t2;
            double out_ = system.BurstRadius * Math.Sin(theta);
            downwind = Math.Max(downwind, out_ + sideways);
            upwind = Math.Max(upwind, out_ - sideways);
            sum += sideways;
        }
        mean = sum / (steps + 1); // the start pattern is round, so the carry is all that moves the middle
    }

    [Theory]
    [InlineData("rain")]
    [InlineData("thunderstorm")]
    [InlineData("snow")]
    public void TheLandings_AreCentredOnTheAvatar_InAnyWind(string name)
    {
        ScenePresence presence = Start(wind: Vector3.Zero);
        Preset(name);

        // Calm, 6 m/s, and 14 m/s gusting, from the four directions. The source sits on the avatar and its start pattern is
        // round, so the lean's carry is the only thing that moves the landings: the ground covered upwind and downwind
        // may differ by 2 m at most, and the middle of the landings by 1.6 m.
        var winds = new List<Vector3> { Vector3.Zero };
        foreach ((float x, float y) in new[] { (1f, 0f), (-1f, 0f), (0f, 1f), (0f, -1f) })
        {
            winds.Add(new Vector3(6f * x, 6f * y, 0f));
            winds.Add(new Vector3(14f * x, 14f * y, 0f));
            winds.Add(new Vector3(9f * x, 9f * y, 0f)); // the lull after the gust
            winds.Add(new Vector3(14f * x, 14f * y, 0f));
        }
        var report = new List<string>();
        foreach (Vector3 wind in winds)
        {
            _wind!.Wind = wind;
            for (int i = 0; i < 20; i++)
                Frame();
            Primitive.ParticleSystem system = Particles(presence);
            Landings(system, out double down, out double up, out double mean);
            report.Add($"wind {wind.X:F0},{wind.Y:F0}: downwind {down:F1} upwind {up:F1} mean {mean:F1} slant {Slant(system):F3}");
            Assert.True(Math.Abs(down - up) <= 2.0, $"{name} {report[^1]}");
            Assert.True(Math.Abs(mean) <= 1.6, $"{name} {report[^1]}");
        }
    }

    [Theory]
    [InlineData("rain")]
    [InlineData("thunderstorm")]
    [InlineData("snow")]
    public void TheStreaks_StillSlantWithTheWind_AndAStrongerWindSlantsMore(string name)
    {
        ScenePresence presence = Start(wind: new Vector3(1f, 0f, 0f));
        Preset(name);
        double light = Slant(Particles(presence));

        _wind!.Wind = new Vector3(20f, 0f, 0f);
        for (int i = 0; i < 20; i++)
            Frame();
        Primitive.ParticleSystem strong = Particles(presence);

        Assert.True(strong.PartAcceleration.X > 0f, "downwind");
        Assert.True(Slant(strong) > light, $"{name}: light {light:F3} strong {Slant(strong):F3}");
        Assert.True(Slant(strong) >= 0.03, $"{name}: slant {Slant(strong):F3}");
    }

    /// <summary>The speed the server gives a walking avatar (ScenePresence.AgentControlNormalVel, m/s), taken as the walking speed.</summary>
    // Rain and thunderstorm as the build before the slower snow sent them (calm; and at 6 m/s along x, the lean).
    private const float RainAge = 2.2070312f, StormAge = 1.8085938f, RainRate = 0.01171875f, StormRate = 0.01171875f;
    private const double RainAlive = 1695, StormAlive = 2932.33;
    private const float RainLean = 0.25f, StormLean = 0.5625f;
    private const byte RainBurst = 9, StormBurst = 19;

    private const double WalkSpeed = ScenePresence.AgentControlNormalVel;
    private const double RunSpeed = 5.1;
    private const double Around = 4.0;
    private const double BandHeight = 4.0;

    /// <summary>
    /// How many particles of a system are in the air within <paramref name="around"/> m (sideways) of an avatar walking at
    /// <paramref name="speed"/> in a direction, in each band of height above the ground, once the fall has settled:
    /// each particle was released <c>age</c> ago (picked evenly over its life) where the avatar then was, and has fallen
    /// and been carried since, from rest (as the viewer simulates them, and as the avatar's own sources do).
    /// </summary>
    private static double[] InTheAirAround(Primitive.ParticleSystem system, double speed, double dirX, double dirY, int bands = 4)
    {
        const int samples = 400_000;
        var random = new Random(5);
        var counts = new double[bands];
        double g = -system.PartAcceleration.Z;
        for (int i = 0; i < samples; i++)
        {
            double theta = system.InnerAngle + random.NextDouble() * (system.OuterAngle - system.InnerAngle);
            double azimuth = random.NextDouble() * 2 * Math.PI;
            double life = random.NextDouble() * system.PartMaxAge;
            double x = system.BurstRadius * Math.Sin(theta) * Math.Cos(azimuth) + 0.5 * system.PartAcceleration.X * life * life - speed * dirX * life;
            double y = system.BurstRadius * Math.Sin(theta) * Math.Sin(azimuth) + 0.5 * system.PartAcceleration.Y * life * life - speed * dirY * life;
            double height = system.BurstRadius * Math.Cos(theta) - 0.5 * g * life * life + FeetBelow;
            if (height < 0 || x * x + y * y > Around * Around)
                continue;
            int band = (int)(height / BandHeight);
            if (band < bands)
                counts[band]++;
        }
        double alive = Alive(system);
        for (int band = 0; band < bands; band++)
            counts[band] *= alive / samples;
        return counts;
    }

    [Theory]
    [InlineData("rain", 0f)]
    [InlineData("thunderstorm", 0f)]
    [InlineData("snow", 0f)]
    [InlineData("rain", 6f)]
    [InlineData("thunderstorm", 6f)]
    [InlineData("snow", 6f)]
    public void AWalkingAvatar_StaysInsideTheFall_WithParticlesAroundItAtEveryHeight(string name, float windSpeed)
    {
        ScenePresence presence = Start(wind: new Vector3(windSpeed, 0f, 0f));
        Preset(name);

        // An avatar walking at the server's normal speed, in each of four directions, has at least 8 particles in the air
        // within 4 m of it in every 4 m of height up to the fall's top (16 m for rain and thunderstorm, 12 m for snow, which
        // starts no higher than 9.7 m); running (5.1 m/s) it still has 3. For snow these are the flakes just released near
        // the avatar: a flake needs about 7.9 s to land, so a walker is ahead of the ones that land; it is not left in
        // clear air. Standing, there are 100 or more in every band.
        Primitive.ParticleSystem system = Particles(presence);
        int bands = name == "snow" ? 3 : 4;
        if (name == "snow")
            Assert.True(InTheAirAround(system, 0, 1, 0, bands).Min() >= 100);
        foreach ((double dx, double dy) in new[] { (1.0, 0.0), (-1.0, 0.0), (0.0, 1.0), (0.0, -1.0) })
        {
            double[] walking = InTheAirAround(system, WalkSpeed, dx, dy, bands);
            double[] running = InTheAirAround(system, RunSpeed, dx, dy, bands);
            Assert.True(walking.Min() >= 8, $"{name} wind {windSpeed}: walking ({dx},{dy}) {string.Join(", ", walking.Select(d => d.ToString("F1")))}");
            Assert.True(running.Min() >= 3, $"{name} wind {windSpeed}: running ({dx},{dy}) {string.Join(", ", running.Select(d => d.ToString("F1")))}");
        }
    }

    [Theory]
    [InlineData("rain")]
    [InlineData("thunderstorm")]
    public void TheHighestParticle_ReachesTheGroundWithinThreeSeconds(string name)
    {
        ScenePresence presence = Start();

        Preset(name);

        // The sooner a particle lands, the less far behind a walking avatar the fall's middle is left.
        Primitive.ParticleSystem system = Particles(presence);
        double above = system.BurstRadius * Math.Cos(system.InnerAngle) + FeetBelow;
        double seconds = Math.Sqrt(2 * above / -system.PartAcceleration.Z);
        Assert.True(seconds <= 3.0, $"{name}: {seconds:F2} s");
    }

    [Fact]
    public void AGust_ChangesTheLeanOnly_SoTheViewerKeepsTheFallAndTheSound()
    {
        ScenePresence presence = Start(wind: new Vector3(0f, 0f, 0f));
        Preset("rain");
        Primitive.ParticleSystem calm = Particles(presence);
        UUID loop = presence.OwnViewerLoopSound;
        int sent = Client(presence).FullUpdates.Count;

        _wind!.Wind = new Vector3(10f, 6f, 0f);
        for (int i = 0; i < 20; i++)
            Frame();

        Primitive.ParticleSystem gust = Particles(presence);
        Assert.True(Client(presence).FullUpdates.Count > sent, "the new lean is sent");
        Assert.True(gust.PartAcceleration.X > calm.PartAcceleration.X + 0.2f);
        Assert.True(gust.PartAcceleration.Y > calm.PartAcceleration.Y + 0.1f);
        // The viewer keeps the live particles of a source whose age is unchanged (LLViewerPartSourceScript::unpackPSS
        // starts the source again only when the age changes), so nothing else may differ.
        Assert.Equal(calm.PartMaxAge, gust.PartMaxAge);
        Assert.Equal(calm.BurstRate, gust.BurstRate);
        Assert.Equal(calm.BurstPartCount, gust.BurstPartCount);
        Assert.Equal(calm.BurstRadius, gust.BurstRadius);
        Assert.Equal(calm.PartAcceleration.Z, gust.PartAcceleration.Z);
        Assert.Equal(loop, presence.OwnViewerLoopSound);
    }

    [Fact]
    public void AGentleWaver_SendsNothing()
    {
        ScenePresence presence = Start(wind: new Vector3(5f, 0f, 0f));
        Preset("rain");
        int sent = Client(presence).FullUpdates.Count;

        _wind!.Wind = new Vector3(5.2f, 0.1f, 0f);
        for (int i = 0; i < 20; i++)
            Frame();

        Assert.Equal(sent, Client(presence).FullUpdates.Count);
    }

    [Fact]
    public void SnowFlakes_AreNotLitByTheSky_AndFallSlowly()
    {
        ScenePresence presence = Start();
        Preset("rain");
        Primitive.ParticleSystem rain = Particles(presence);

        Preset("snow");

        Primitive.ParticleSystem system = Particles(presence);
        Assert.True((Flags(presence) & Emissive) != 0);
        Assert.True(system.PartEndColor.A >= 0.85f, $"alpha {system.PartEndColor.A}");
        Assert.True(-system.PartAcceleration.Z < -rain.PartAcceleration.Z, "snow falls more slowly than rain");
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

    [Fact]
    public void TheSheetPictures_AreNotInTheAssetSetOrTheLibrary()
    {
        // A particle is one streak or one flake and needs no picture of ours (the viewer's default particle is used).
        string appData = AppData();
        string[] ids = ["2a8016e5-194b-415c-9674-773789c29964", "5457c159-4d44-4f04-95de-e1308d7551ca"];
        string assets = Path.Combine(appData, "assets", "TexturesAssetSet");
        string library = Path.Combine(appData, "inventory", "TexturesLibrary", "TexturesLibraryItems.xml");

        Assert.False(File.Exists(Path.Combine(assets, "WeatherRainSheet.j2c")));
        Assert.False(File.Exists(Path.Combine(assets, "WeatherSnowSheet.j2c")));
        string assetSet = File.ReadAllText(Path.Combine(assets, "TexturesAssetSet.xml"));
        string items = File.ReadAllText(library);
        foreach (string id in ids)
        {
            Assert.DoesNotContain(id, assetSet);
            Assert.DoesNotContain(id, items);
        }
    }
}
