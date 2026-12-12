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
    /// <summary>A wind module whose wind is the same everywhere.</summary>
    private class FlatWind : DispatchProxy
    {
        public Vector3 Wind;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == "WindSpeedAt")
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
        Assert.Equal(Primitive.ParticleSystem.SourcePattern.Explode, system.Pattern);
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
    public void Thunderstorm_FallsHeavierThanRain()
    {
        ScenePresence presence = Start();
        Preset("rain");
        Primitive.ParticleSystem rain = Particles(presence);

        Preset("thunderstorm");
        Primitive.ParticleSystem storm = Particles(presence);

        Assert.True(Alive(storm) > Alive(rain) * 1.5, $"storm {Alive(storm)} rain {Alive(rain)}");
    }

    [Fact]
    public void Rain_IsStreaks_AndSnowIsSlowerFlakes()
    {
        ScenePresence presence = Start();
        Preset("rain");
        Primitive.ParticleSystem rain = Particles(presence);
        Preset("snow");
        Primitive.ParticleSystem snow = Particles(presence);

        Assert.True(rain.PartStartScaleY > rain.PartStartScaleX * 5, "a rain drop is a streak");
        Assert.Equal(snow.PartStartScaleX, snow.PartStartScaleY);
        Assert.True(-snow.PartAcceleration.Z < -rain.PartAcceleration.Z / 10, "snow falls slowly");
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

    [Fact]
    public void TheWind_BendsTheFall()
    {
        ScenePresence presence = Start(wind: new Vector3(6f, 0f, 0f));
        Preset("rain");
        Primitive.ParticleSystem windy = Particles(presence);

        Assert.True(windy.PartAcceleration.X > 1f, $"x {windy.PartAcceleration.X}");
        Assert.InRange(windy.PartAcceleration.Y, -0.01f, 0.01f);
        Assert.True(windy.PartAcceleration.Z < -5f, "it still falls");
    }

    [Fact]
    public void AChangeOfWind_BendsTheFallAgain()
    {
        ScenePresence presence = Start(wind: new Vector3(0f, 0f, 0f));
        Preset("snow");
        Assert.InRange(Particles(presence).PartAcceleration.Y, -0.001f, 0.001f);
        int sent = Client(presence).FullUpdates.Count;

        _wind!.Wind = new Vector3(0f, -5f, 0f);
        for (int i = 0; i < 20; i++)
            Frame();

        Assert.True(Particles(presence).PartAcceleration.Y < -0.05f);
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
    public void TheDefaultCap_IsTwoThousandFiveHundred()
    {
        ScenePresence presence = Start();
        Preset("thunderstorm");

        Assert.InRange(Alive(Particles(presence)), 2000, 2500 * 1.01);
    }

    [Theory]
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
    private const uint Wind = 8, FollowVelocity = 32, Emissive = 256;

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
        // starts with the burst speed at most.
        bool sphere = system.Pattern == Primitive.ParticleSystem.SourcePattern.Explode;
        highestStart = sphere ? system.BurstRadius : system.BurstRadius * Math.Cos(system.InnerAngle);
        bool wind = (flags & Wind) != 0;
        double z = highestStart, speed = sphere ? system.BurstSpeedMax : 0;
        for (int step = 0; step < (int)Math.Floor(system.PartMaxAge / ViewerStep); step++)
        {
            z += speed * ViewerStep;
            speed = (wind ? speed * (1 - 0.1 * ViewerStep) : speed) + system.PartAcceleration.Z * ViewerStep;
        }
        return -z;
    }

    [Theory]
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
        Assert.InRange(Alive(system), 1, 2500 * 1.01); // the default cap of one avatar
    }

    [Theory]
    [InlineData("rain")]
    [InlineData("thunderstorm")]
    public void RainStreaks_AreThinLongGreyWhiteAndHalfTransparent(string name)
    {
        ScenePresence presence = Start();

        Preset(name);

        Primitive.ParticleSystem system = Particles(presence);
        uint flags = Flags(presence);
        Assert.True((flags & FollowVelocity) != 0, $"flags {flags}"); // aligned with the fall
        Assert.True((flags & Emissive) == 0, $"flags {flags}");       // lit by the sky like anything else
        Assert.True(system.PartStartScaleY >= 1.5f, $"length {system.PartStartScaleY}");
        Assert.True(system.PartStartScaleX <= 0.05f, $"width {system.PartStartScaleX}");
        Assert.InRange(system.PartStartColor.A, 0.4f, 0.6f);
        Color4 c = system.PartStartColor;
        float spread = Math.Max(c.R, Math.Max(c.G, c.B)) - Math.Min(c.R, Math.Min(c.G, c.B));
        Assert.True(c.R >= 0.7f && c.G >= 0.7f && c.B >= 0.7f && spread <= 0.1f, $"colour {c}");
    }

    [Theory]
    [InlineData("rain", 2f)]
    [InlineData("thunderstorm", 2f)]
    [InlineData("snow", 0.25f)]
    public void EachParticle_IsSentASlightlyDifferentWay(string name, float atLeast)
    {
        ScenePresence presence = Start();

        Preset(name);

        // The viewer gives a burst particle a speed between these two along its own direction from the avatar.
        Primitive.ParticleSystem system = Particles(presence);
        Assert.Equal(0f, system.BurstSpeedMin);
        Assert.True(system.BurstSpeedMax >= atLeast, $"{system.BurstSpeedMax}");
        Assert.True(system.BurstSpeedMax <= 5f, "a little, not a fountain");
    }

    private static readonly double[] RingEdges = [0, 5, 10, 15, 20, 25, 30];

    /// <summary>
    /// Where the particles of a system reach the ground, as the viewer places them (LLViewerPartSourceScript::update:
    /// a random direction from the source, a start BurstRadius along it, a speed between the two limits along it) and
    /// the fall carries them, without wind. Counts per square metre in rings round the avatar, and the farthest landing.
    /// </summary>
    private static double[] LandingDensity(Primitive.ParticleSystem system, out double farthest)
    {
        const int samples = 400_000;
        var random = new Random(7);
        double[] counts = new double[RingEdges.Length - 1];
        farthest = 0;
        double a = system.PartAcceleration.Z;
        for (int i = 0; i < samples; i++)
        {
            double dx, dy, dz;
            if (system.Pattern == Primitive.ParticleSystem.SourcePattern.Explode)
            {
                double mvs;
                do
                {
                    dx = random.NextDouble() * 2 - 1;
                    dy = random.NextDouble() * 2 - 1;
                    dz = random.NextDouble() * 2 - 1;
                    mvs = dx * dx + dy * dy + dz * dz;
                }
                while (mvs > 1 || mvs < 0.01);
                double mag = Math.Sqrt(mvs);
                dx /= mag; dy /= mag; dz /= mag;
            }
            else
            {
                double theta = system.InnerAngle + random.NextDouble() * (system.OuterAngle - system.InnerAngle);
                double azimuth = random.NextDouble() * 2 * Math.PI;
                dx = Math.Sin(theta) * Math.Cos(azimuth);
                dy = Math.Sin(theta) * Math.Sin(azimuth);
                dz = Math.Cos(theta);
            }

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
            for (int ring = 0; ring < counts.Length; ring++)
            {
                if (r >= RingEdges[ring] && r < RingEdges[ring + 1])
                    counts[ring]++;
            }
        }
        for (int ring = 0; ring < counts.Length; ring++)
            counts[ring] /= Math.PI * (RingEdges[ring + 1] * RingEdges[ring + 1] - RingEdges[ring] * RingEdges[ring]);
        return counts;
    }

    [Theory]
    [InlineData("rain")]
    [InlineData("thunderstorm")]
    [InlineData("snow")]
    public void TheFall_ReachesAboutThirtyMetres_AndIsEvenFromTheAvatarOut(string name)
    {
        ScenePresence presence = Start();

        Preset(name);

        double[] density = LandingDensity(Particles(presence), out double farthest);
        Assert.True(farthest >= 30, $"{name}: farthest landing {farthest:F1} m");
        Assert.True(farthest <= 50, $"{name}: farthest landing {farthest:F1} m");
        double most = density.Max(), least = density.Min();
        Assert.True(least > 0 && most / least <= 2.0,
            $"{name}: per square metre by 5 m ring {string.Join(", ", density.Select(d => d.ToString("G3")))}");
    }

    [Fact]
    public void AGust_ChangesTheLeanOnly_SoTheViewerKeepsTheFallAndTheSound()
    {
        ScenePresence presence = Start(wind: new Vector3(0f, 0f, 0f));
        Preset("rain");
        Primitive.ParticleSystem calm = Particles(presence);
        UUID loop = presence.OwnViewerLoopSound;
        int sent = Client(presence).FullUpdates.Count;

        _wind!.Wind = new Vector3(5f, 3f, 0f);
        for (int i = 0; i < 20; i++)
            Frame();

        Primitive.ParticleSystem gust = Particles(presence);
        Assert.True(Client(presence).FullUpdates.Count > sent, "the new lean is sent");
        Assert.True(gust.PartAcceleration.X > calm.PartAcceleration.X + 0.5f);
        Assert.True(gust.PartAcceleration.Y > calm.PartAcceleration.Y + 0.3f);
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
    public void SnowFlakes_AreLargeEnoughToSeeAtTenMetres_AndNotLitByTheSky()
    {
        ScenePresence presence = Start();

        Preset("snow");

        Primitive.ParticleSystem system = Particles(presence);
        Assert.True((Flags(presence) & Emissive) != 0);
        Assert.True(system.PartStartScaleX >= 0.15f, $"size {system.PartStartScaleX}");
        Assert.True(system.PartStartColor.A >= 0.85f, $"alpha {system.PartStartColor.A}");
    }
}
