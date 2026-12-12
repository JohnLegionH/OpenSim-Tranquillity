/*
 * Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using Nini.Config;
using OpenMetaverse;
using OpenSim.Region.Framework.Interfaces;
using OpenSim.Region.Framework.Scenes;

namespace OpenSim.Region.CoreModules.World.LightShare;

/// <summary>The [Weather] settings of falling rain and snow.</summary>
internal sealed class WeatherFallSettings
{
    /// <summary>
    /// A viewer keeps one count of particles for everything it draws (the viewer's RenderMaxPartCount setting,
    /// 4096 by default and at most 8192) and thins new emission above 90% of it. Rain or snow alone is kept to a
    /// little over half of the default, so the rest of a scene still has room.
    /// </summary>
    public const int DefaultMaxParticles = 2500;

    /// <summary>The most particles one avatar's viewer is asked to keep alive at once; 0 shows none.</summary>
    public int MaxParticles { get; private set; } = DefaultMaxParticles;

    /// <summary>The picture each particle of rain and thunderstorm carries: assets of the default library; zero for the viewer's own default particle.</summary>
    public UUID RainTexture { get; private set; } = new("2a8016e5-194b-415c-9674-773789c29964");

    /// <summary>The picture each particle of snow carries.</summary>
    public UUID SnowTexture { get; private set; } = new("5457c159-4d44-4f04-95de-e1308d7551ca");

    /// <summary>The settings, or null when weather or its precipitation is not enabled.</summary>
    public static WeatherFallSettings Read(IConfig weather)
    {
        if (weather is null || !bool.TryParse(weather.GetString("enabled", "false"), out bool enabled) || !enabled)
            return null;
        if (bool.TryParse(weather.GetString("precipitation", "true"), out bool precipitation) && !precipitation)
            return null;

        var settings = new WeatherFallSettings
        {
            MaxParticles = Math.Clamp(weather.GetInt("precipitation_max_particles", DefaultMaxParticles), 0, 4096),
        };
        settings.RainTexture = Id(weather, "texture_rain", settings.RainTexture);
        settings.SnowTexture = Id(weather, "texture_snow", settings.SnowTexture);
        return settings;
    }

    private static UUID Id(IConfig weather, string key, UUID fallback)
    {
        string text = weather.GetString(key, null);
        if (text is null)
            return fallback;
        if (text.Trim().Length == 0)
            return UUID.Zero;
        return UUID.TryParse(text.Trim(), out UUID id) ? id : fallback;
    }
}

/// <summary>
/// Rain and snow falling around each avatar, with no object in the region.
/// <para>
/// A viewer takes the particle system of any object update, an avatar's included (LLViewerObject::processUpdateMessage
/// in the viewer's llviewerobject.cpp reads the PSBlock for every object type), and emits from the avatar's position
/// (LLViewerPartSourceScript::update in llviewerpartsource.cpp). So the avatar's own full update carries one
/// (<see cref="ScenePresence.OwnViewerParticles"/>), sent to that avatar's viewer alone: the particles follow the
/// avatar, nobody else is sent them, nothing is placed in the region or saved, and a visitor has nothing to select,
/// edit or take.
/// </para>
/// <para>
/// A particle is a clump: a square that carries a soft round picture of many streaks (rain) or a few flakes (snow) on a
/// transparent ground, fading to nothing well inside the square so no edge shows (the library textures
/// WeatherRainSheet and WeatherSnowSheet), so a few hundred to a thousand particles show many thousands of drops. A
/// viewer draws a particle with the follow-velocity flag as a square whose up edge lies along the particle's velocity as
/// seen from the camera (LLVOPartGroup::getGeometry in llvopartgroup.cpp), so the streaks in the picture point along the
/// fall wherever it leans.
/// </para>
/// <para>
/// What a particle system gives for variety, and what it does not. It gives: a start and an end size and colour that the
/// viewer runs in a straight line over each particle's life (so clumps of every size and opacity are in the air at once,
/// and each fades in), a cone of start directions, a start speed picked between two limits, and the release as bursts at
/// a fixed interval. It does not give: a different picture, size or colour for each particle, a turn of the picture,
/// a fade in and out in the same life (one straight line has no second turn), or a second system on the same avatar.
/// </para>
/// <para>
/// The source is a cone above the avatar, 36 m from the avatar to where a clump starts, opening up to about 57 degrees
/// from straight up (the viewer picks the angle evenly between the two, LLViewerPartSourceScript::update). The clumps
/// start 19 to 36 m up and fall by acceleration from a small start speed along the cone, so they differ in start height
/// and speed and reach the ground one after another between the avatar and about 35 m out, at every distance in
/// between. They are released a few at a time at the shortest interval the viewer allows, not in batches, so nothing
/// arrives as a wave. They are not stopped by a roof, as no viewer particle is.
/// </para>
/// <para>
/// One wind decides the lean: the region's wind at the avatar (see <see cref="WeatherWind"/>), added to the sheets'
/// horizontal acceleration, and the system is sent again when it changes. A particle that starts at rest and
/// accelerates evenly in both directions keeps the same slant for its whole fall. (The viewer's own wind flag is left
/// off: it pulls a particle only weakly towards the wind and slows its fall.)
/// </para>
/// </summary>
internal sealed class WeatherFall
{
    private const long CheckMs = 200;
    /// <summary>The wind at an avatar is read this often at most, so a changing wind does not send an update each frame.</summary>
    private const long WindCheckMs = 2000;

    /// <param name="Share">The part of an avatar's particle cap this system keeps alive at once.</param>
    /// <param name="Lean">Sideways acceleration per metre per second of wind.</param>
    /// <param name="MaxSlant">The most the fall leans, as sideways over downward acceleration (1 is 45 degrees).</param>
    /// <param name="StartSize">The side of a clump when it starts; it grows to <paramref name="EndSize"/>, so sizes are mixed.</param>
    /// <param name="Speed">The most a clump is thrown along its start direction (from 0); a small spread that staggers arrivals.</param>
    /// <param name="Radius">Distance from the avatar at which a sheet starts.</param>
    /// <param name="Cone">The widest angle from straight up at which a sheet starts, in radians.</param>
    private sealed record Profile(
        float Share, float MaxAge, float Fall, float Lean, float MaxSlant, float StartSize, float EndSize,
        Vector3 Color, float StartAlpha, float EndAlpha, float Radius, float Cone, float Speed, uint Flags, bool Snow);

    // The viewer's particle data flags (the LSL PSYS_PART_ values).
    private const uint InterpColor = 1;     // the colour runs from the start value to the end value over the particle's life
    private const uint InterpScale = 2;     // so does the size
    private const uint FollowVelocity = 32; // the sheet's up edge lies along its fall
    private const uint Emissive = 256;      // drawn at full brightness, not lit by the sky, so it shows under a dark one

    // Every size, age and speed below is a multiple of what the legacy particle block can hold (1/32 for a scale and an
    // angle, 1/256 for an age and a speed, 1/128 for an acceleration), so what the viewer reads is what is written here.
    // A viewer takes at most 4 m for a scale (MAX_PART_SCALE in llpartdata.cpp).
    //
    // A clump starts up to Radius above the avatar's position and rises by its start speed, then falls
    // Fall * age^2 / 2. The viewer steps a particle by up to 0.1 s, which loses about Fall * MaxAge * 0.05 of that. The fall
    // has to end more than a metre below the feet of the tallest avatar (about 1.2 m below its position); WeatherFallTests
    // checks it.
    //
    // Each clump fades in over its life (the colour runs from no opacity to the full one), so none shows up in mid air,
    // and grows (the size runs from the start to the end value), so the air holds clumps of every size at once. It ends
    // below the ground, where terrain hides it; the viewer's straight-line colour cannot also fade it out.
    //
    // Rain: light grey-white streaks, lit by the sky, a slight lean, clumps of 1.5 to 4 m. A thunderstorm keeps about
    // twice as many alive, falls faster, is darker and more opaque, and leans a lot and with the gusts. Snow: many small
    // clumps of a few flakes, 0.5 to 1.2 m, falling slowly, nearly straight down, with a little drift from its start speed.
    private static readonly Profile Rain = new(0.22f, 3.5f, -8f, 0.12f, 0.3f, 1.5f, 4f, new Vector3(0.92f, 0.94f, 0.97f), 0f, 0.7f, 36f, 1f, 1.5f, FollowVelocity, false);
    private static readonly Profile Storm = new(0.5f, 3.5f, -12f, 0.5f, 1f, 2f, 4f, new Vector3(0.8f, 0.83f, 0.88f), 0f, 0.9f, 36f, 1f, 1.5f, FollowVelocity, false);
    private static readonly Profile Snow = new(0.6f, 28f, -0.125f, 0.006f, 0.3f, 0.5f, 1.2f, new Vector3(1f, 1f, 1f), 0f, 1f, 36f, 1f, 0.25f, Emissive, true);

    /// <summary>
    /// The viewer refuses a burst interval under 0.01 s (LLPartSysData in llpartdata.cpp) and the block counts it in 1/256 s,
    /// so the shortest is 3/256 s. A burst holds at most this many, and the fewest that reach the wanted count are used.
    /// </summary>
    private const int TicksPerSecond = 256;
    private const int FewestTicks = 3;
    private const int MostPerBurst = 6;

    private sealed class Listener
    {
        public ScenePresence Presence;
        public byte[] Sent;
        public long WindAt;
        public byte[] Wanted;
    }

    private readonly Scene m_scene;
    private readonly WeatherFallSettings m_settings;
    private readonly Func<long> m_clock;
    private readonly object m_lock = new();
    private readonly Dictionary<UUID, Listener> m_listeners = new();
    private volatile string m_preset;
    private long m_checkAt;

    public WeatherFall(Scene scene, WeatherFallSettings settings, Func<long> clockMs)
    {
        m_scene = scene;
        m_settings = settings;
        m_clock = clockMs;
    }

    /// <summary>The preset to fall from the next check on; null, or one without rain or snow, for none.</summary>
    public void Set(string preset)
    {
        m_preset = preset;
        m_checkAt = 0;
        lock (m_lock)
        {
            foreach (Listener listener in m_listeners.Values)
                listener.WindAt = 0;
        }
    }

    public void Tick()
    {
        lock (m_lock)
        {
            long now = m_clock();
            if (now < m_checkAt)
                return;
            m_checkAt = now + CheckMs;

            Profile profile = ProfileOf(m_preset);
            if (profile is null && m_listeners.Count == 0)
                return;

            var present = new HashSet<UUID>();
            m_scene.ForEachRootScenePresence(presence =>
            {
                if (presence.IsNPC || presence.IsInTransit)
                    return;
                present.Add(presence.UUID);
                Update(presence, profile, now);
            });

            foreach (UUID gone in m_listeners.Keys.Where(id => !present.Contains(id)).ToList())
                m_listeners.Remove(gone);
        }
    }

    /// <summary>The avatar is leaving the region: its viewer keeps the avatar, so the particles must be stopped.</summary>
    public void Leave(ScenePresence presence)
    {
        lock (m_lock)
        {
            if (m_listeners.Remove(presence.UUID, out Listener listener) && listener.Sent is not null)
                Send(presence, null);
        }
    }

    private static Profile ProfileOf(string preset) => preset switch
    {
        "rain" => Rain,
        "thunderstorm" => Storm,
        "snow" => Snow,
        _ => null,
    };

    private void Update(ScenePresence presence, Profile profile, long now)
    {
        if (!m_listeners.TryGetValue(presence.UUID, out Listener listener) || listener.Presence != presence)
            m_listeners[presence.UUID] = listener = new Listener { Presence = presence };

        if (profile is null || m_settings.MaxParticles <= 0)
        {
            listener.Wanted = null;
        }
        else if (listener.Wanted is null || now >= listener.WindAt)
        {
            listener.WindAt = now + WindCheckMs;
            Vector3 wind = WeatherWind.At(m_scene, presence);
            listener.Wanted = Build(profile, wind, m_settings.MaxParticles, profile.Snow ? m_settings.SnowTexture : m_settings.RainTexture);
        }

        if (!Same(listener.Wanted, listener.Sent))
        {
            Send(presence, listener.Wanted);
            listener.Sent = listener.Wanted;
        }
    }

    private static bool Same(byte[] a, byte[] b)
        => a is null || b is null ? a is null && b is null : a.AsSpan().SequenceEqual(b);

    private static void Send(ScenePresence presence, byte[] particles)
    {
        presence.OwnViewerParticles = particles;
        presence.ControllingClient.SendEntityFullUpdateImmediate(presence);
    }

    private static byte[] Build(Profile profile, Vector3 wind, int maxParticles, UUID texture)
    {
        // Alive at once: particles per burst times the age over the burst interval. The profile's share of the cap is what
        // is kept alive, and never more than the cap. The clumps are released steadily: the shortest interval the viewer
        // allows, and the fewest per burst that reach the count (one or two for most), so they do not come in batches.
        // The interval is a whole number of 1/256 s (the block's step), rounded to the nearest count and up when the
        // count would pass the cap. A cap so small that even one burst of one is under half a clump still shows half one.
        float budget = Math.Min(Math.Max(maxParticles * profile.Share, Math.Min(maxParticles, 0.5f)), maxParticles);
        int perBurst = 1;
        while (perBurst < MostPerBurst && perBurst * profile.MaxAge * TicksPerSecond / FewestTicks < budget * 0.9f)
            perBurst++;
        int ticks = Math.Clamp((int)MathF.Round(perBurst * profile.MaxAge * TicksPerSecond / budget), FewestTicks, 65535);
        while (ticks < 65535 && perBurst * profile.MaxAge * TicksPerSecond / ticks > maxParticles)
            ticks++;
        float rate = ticks / (float)TicksPerSecond;

        (float leanX, float leanY) = Lean(wind, profile);
        var system = new Primitive.ParticleSystem
        {
            CRC = 1,
            PartFlags = 0x02, // the angles are measured as the viewer's current definition has them (LL_PART_USE_NEW_ANGLE)
            Pattern = Primitive.ParticleSystem.SourcePattern.AngleCone,
            InnerAngle = 0f,
            OuterAngle = profile.Cone,
            BurstRadius = profile.Radius,
            BurstRate = rate,
            BurstPartCount = (byte)perBurst,
            BurstSpeedMin = 0f,
            BurstSpeedMax = profile.Speed, // a small spread: it staggers the arrivals and does not turn the fall
            PartMaxAge = profile.MaxAge,
            PartAcceleration = new Vector3(leanX, leanY, profile.Fall),
            PartDataFlags = (Primitive.ParticleSystem.ParticleDataFlags)(profile.Flags | InterpColor | InterpScale),
            PartStartColor = new Color4(profile.Color.X, profile.Color.Y, profile.Color.Z, profile.StartAlpha),
            PartEndColor = new Color4(profile.Color.X, profile.Color.Y, profile.Color.Z, profile.EndAlpha),
            PartStartScaleX = profile.StartSize,
            PartStartScaleY = profile.StartSize,
            PartEndScaleX = profile.EndSize,
            PartEndScaleY = profile.EndSize,
            Texture = texture,
            BlendFuncSource = 7, // source alpha
            BlendFuncDest = 9,   // one minus source alpha
        };
        return system.GetBytes();
    }

    /// <summary>
    /// The sideways acceleration for a wind: the wind's horizontal vector times the profile's lean, kept to the profile's
    /// greatest slant, and rounded to a step of about 1/32 of the fall (under 2 degrees of lean), so a wind that wavers
    /// sends nothing and a gust sends only the new lean: the viewer keeps the live particles of a source whose age is
    /// unchanged and gives the next ones the new lean.
    /// </summary>
    private static (float X, float Y) Lean(Vector3 wind, Profile profile)
    {
        float x = wind.X * profile.Lean, y = wind.Y * profile.Lean;
        float most = profile.MaxSlant * MathF.Abs(profile.Fall);
        float size = MathF.Sqrt(x * x + y * y);
        if (size > most)
        {
            x *= most / size;
            y *= most / size;
        }
        float step = MathF.Max(MathF.Abs(profile.Fall) / 32f, 1f / 128f);
        return (MathF.Round(x / step) * step, MathF.Round(y / step) * step);
    }
}
