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
    public void Thunderstorm_IsPlainlyHeavierThanRain_InSheetsOpacityAndSpeed()
    {
        ScenePresence presence = Start();
        Preset("rain");
        Primitive.ParticleSystem rain = Particles(presence);

        Preset("thunderstorm");
        Primitive.ParticleSystem storm = Particles(presence);

        Assert.True(Alive(storm) > Alive(rain) * 1.8, $"storm {Alive(storm)} rain {Alive(rain)}");
        Assert.True(storm.PartEndColor.A > rain.PartEndColor.A + 0.1f, $"opacity {storm.PartEndColor.A} against {rain.PartEndColor.A}");
        Assert.True(-storm.PartAcceleration.Z > -rain.PartAcceleration.Z * 1.3f, "it falls faster");
    }

    [Theory]
    [InlineData("rain")]
    [InlineData("thunderstorm")]
    [InlineData("snow")]
    public void EachParticle_IsALargeSquareSheet_ThatGrowsAsItFalls(string name)
    {
        ScenePresence presence = Start();

        Preset(name);

        // A sheet carries a picture of many drops, so a few hundred particles show thousands. The viewer takes up to
        // 4 m for a scale (MAX_PART_SCALE in llpartdata.cpp); a sheet starts smaller than it ends, so sizes are mixed.
        Primitive.ParticleSystem system = Particles(presence);
        Assert.Equal(system.PartStartScaleX, system.PartStartScaleY);
        Assert.Equal(system.PartEndScaleX, system.PartEndScaleY);
        Assert.InRange(system.PartStartScaleX, 2f, 3.5f);
        Assert.InRange(system.PartEndScaleX, 3.5f, 4f);
        Assert.True((Flags(presence) & InterpScale) != 0, "the size runs from start to end");
        Assert.True((Flags(presence) & InterpColor) != 0, "a sheet fades in, so none appears out of the air");
        Assert.True(system.PartStartColor.A < system.PartEndColor.A);
        Assert.InRange(Alive(system), 150, 1200); // a few hundred to a thousand sheets, not thousands of streaks
    }

    [Theory]
    [InlineData("rain", "980eb98e-4aba-449f-bbcf-039394c7f5dd")]
    [InlineData("thunderstorm", "980eb98e-4aba-449f-bbcf-039394c7f5dd")]
    [InlineData("snow", "2ce3257b-3dbe-463c-87f4-e6d446c9f4f9")]
    public void TheSheet_IsTheLibraryTextureOfThePreset(string name, string texture)
    {
        ScenePresence presence = Start();

        Preset(name);

        Assert.Equal(new UUID(texture), Particles(presence).Texture);
    }

    [Fact]
    public void TheSheetTextures_CanBeReplacedInTheWeatherSection_OrLeftEmpty()
    {
        UUID mine = UUID.Random();
        ScenePresence presence = Start(c => { c.Set("texture_rain", mine.ToString()); c.Set("texture_snow", ""); });

        Preset("rain");
        Assert.Equal(mine, Particles(presence).Texture);
        Preset("thunderstorm");
        Assert.Equal(mine, Particles(presence).Texture);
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

        Assert.InRange(lull, 0.2, 0.6);
        Assert.InRange(gust, lull + 0.2, 1.0001); // 45 degrees at the most, however hard it blows
        Assert.True(Particles(presence).PartAcceleration.X > 0f, "downwind");
    }

    [Fact]
    public void ARainAndAStorm_InTheSameWind_LeanByTheStormsStrongerAmount()
    {
        ScenePresence presence = Start(wind: new Vector3(10f, 0f, 0f));
        Preset("rain");
        double rain = Slant(Particles(presence));
        Preset("thunderstorm");
        double storm = Slant(Particles(presence));

        Assert.True(storm > rain * 2, $"rain {rain} storm {storm}");
    }

    [Fact]
    public void Snow_StaysNearlyVertical_EvenInAStrongWind()
    {
        ScenePresence presence = Start(wind: new Vector3(2f, 0f, 0f));
        Preset("snow");
        Assert.InRange(Slant(Particles(presence)), 0.02, 0.2);

        _wind!.Wind = new Vector3(0f, -25f, 0f);
        for (int i = 0; i < 20; i++)
            Frame();

        Primitive.ParticleSystem snow = Particles(presence);
        Assert.True(snow.PartAcceleration.Y < 0f, "downwind");
        Assert.InRange(Slant(snow), 0.2, 0.36);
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

        Assert.True(Particles(presence).PartAcceleration.Y < -0.03f);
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
    public void TheDefaultCap_IsTwoThousandFiveHundred_AndASheetStormKeepsAFifthToHalfOfIt()
    {
        ScenePresence presence = Start();
        Preset("thunderstorm");

        Assert.InRange(Alive(Particles(presence)), 2500 * 0.3, 2500 * 0.5);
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

        Assert.True(Alive(storm) > Alive(rain) * 1.8, $"cap {cap}: storm {Alive(storm)} rain {Alive(rain)}");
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
    public void RainSheets_AreLightGreyWhite_LitBySkyAndAlongTheFall(string name)
    {
        ScenePresence presence = Start();

        Preset(name);

        Primitive.ParticleSystem system = Particles(presence);
        uint flags = Flags(presence);
        Assert.True((flags & FollowVelocity) != 0, $"flags {flags}"); // the sheet's up edge lies along the fall
        Assert.True((flags & Emissive) == 0, $"flags {flags}");       // lit by the sky like anything else
        Color4 c = system.PartEndColor;
        float spread = Math.Max(c.R, Math.Max(c.G, c.B)) - Math.Min(c.R, Math.Min(c.G, c.B));
        Assert.True(c.R >= 0.7f && c.G >= 0.7f && c.B >= 0.7f && spread <= 0.1f, $"colour {c}");
        Assert.InRange(c.A, 0.5f, 0.95f);
    }

    [Theory]
    [InlineData("rain")]
    [InlineData("thunderstorm")]
    [InlineData("snow")]
    public void EachParticle_FallsAlongTheWind_WithNoRandomSpeedToSwirl(string name)
    {
        ScenePresence presence = Start();

        Preset(name);

        // A random start speed along a random direction (the explode pattern) gave each particle a different way
        // to fall, and the sheets turned with it. The direction of the fall is now the acceleration's alone.
        Primitive.ParticleSystem system = Particles(presence);
        Assert.Equal(0f, system.BurstSpeedMin);
        Assert.Equal(0f, system.BurstSpeedMax);
    }

    private static readonly double[] RingEdges = [0, 5, 10, 15, 20, 25, 30];

    /// <summary>
    /// Where the particles of a system reach the ground, as the viewer places them (LLViewerPartSourceScript::update:
    /// a direction between the cone's two angles, a start BurstRadius along it, a speed between the two limits along it) and
    /// the fall carries them, without wind. The share of the landings in each 5 m ring round the avatar, and the farthest.
    /// </summary>
    private static double[] LandingShares(Primitive.ParticleSystem system, out double farthest)
    {
        const int samples = 400_000;
        var random = new Random(7);
        double[] counts = new double[RingEdges.Length - 1];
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
                if (r >= RingEdges[ring] && r < RingEdges[ring + 1])
                    counts[ring]++;
            }
        }
        for (int ring = 0; ring < counts.Length; ring++)
            counts[ring] /= landed;
        return counts;
    }

    [Theory]
    [InlineData("rain")]
    [InlineData("thunderstorm")]
    [InlineData("snow")]
    public void TheSheets_ComeDownAtEveryDistanceOutToAboutThirtyMetres_CloseOnesIncluded(string name)
    {
        ScenePresence presence = Start();

        Preset(name);

        // Every distance gets the same share of the landings, 5 m ring by 5 m ring: close sheets that fill the view,
        // middle ones and far ones that are small, so the fall has depth and is neither a ring nor a wall.
        double[] share = LandingShares(Particles(presence), out double farthest);
        Assert.InRange(farthest, 29, 32);
        Assert.True(Particles(presence).BurstRadius * Math.Cos(Particles(presence).OuterAngle) > 10,
            "every sheet starts well above the avatar, so none is spent below the ground");
        Assert.True(share.Min() >= 0.12 && share.Max() <= 0.25,
            $"{name}: share of landings by 5 m ring {string.Join(", ", share.Select(d => d.ToString("G3")))}");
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
    public void SnowSheets_AreNotLitByTheSky_AndFallSlowly()
    {
        ScenePresence presence = Start();
        Preset("rain");
        Primitive.ParticleSystem rain = Particles(presence);

        Preset("snow");

        Primitive.ParticleSystem system = Particles(presence);
        Assert.True((Flags(presence) & Emissive) != 0);
        Assert.True(system.PartEndColor.A >= 0.85f, $"alpha {system.PartEndColor.A}");
        Assert.True(-system.PartAcceleration.Z < -rain.PartAcceleration.Z / 10, "snow falls slowly");
    }

    private static readonly UUID RainSheet = new("980eb98e-4aba-449f-bbcf-039394c7f5dd");
    private static readonly UUID SnowSheet = new("2ce3257b-3dbe-463c-87f4-e6d446c9f4f9");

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
        => section.Elements("Key").ToDictionary(k => (string)k.Attribute("Name")!, k => (string)k.Attribute("Value")!);

    [Fact]
    public void TheSheetTextures_AreInTheAssetSetAsJpeg2000CodeStreams()
    {
        string folder = Path.Combine(AppData(), "assets", "TexturesAssetSet");
        var assets = XDocument.Load(Path.Combine(folder, "TexturesAssetSet.xml")).Root!.Elements("Section").Select(Keys).ToList();

        foreach (UUID id in new[] { RainSheet, SnowSheet })
        {
            var asset = Assert.Single(assets, a => a["assetID"] == id.ToString());
            Assert.Equal("0", asset["assetType"]);
            byte[] data = File.ReadAllBytes(Path.Combine(folder, asset["fileName"]));
            Assert.Equal(new byte[] { 0xFF, 0x4F, 0xFF, 0x51 }, data[..4]); // SOC and SIZ of a raw code stream
            Assert.InRange(data.Length, 10_000, 400_000);
        }
    }

    [Fact]
    public void TheSheetTextures_AreItemsInTheTexturesLibrary_AndTheLibraryVersionMovedOn()
    {
        string inventory = Path.Combine(AppData(), "inventory");
        var items = XDocument.Load(Path.Combine(inventory, "TexturesLibrary", "TexturesLibraryItems.xml"))
            .Root!.Elements("Section").Select(Keys).ToList();

        foreach (UUID id in new[] { RainSheet, SnowSheet })
        {
            var item = Assert.Single(items, i => i["assetID"] == id.ToString());
            Assert.Equal("00000112-000f-0000-0000-000100bba001", item["folderID"]);
            Assert.Equal("0", item["assetType"]);
            Assert.Equal("0", item["inventoryType"]);
        }
        Assert.Equal(items.Count, items.Select(i => i["inventoryID"]).Distinct().Count());
        var version = XDocument.Load(Path.Combine(inventory, "Libraries.xml")).Root!.Elements("Section").Select(Keys)
            .First(k => k.ContainsKey("RootVersion"));
        Assert.True(int.Parse(version["RootVersion"]) >= 431, "a library that changed has a new version, or a client keeps its copy");
    }
}
