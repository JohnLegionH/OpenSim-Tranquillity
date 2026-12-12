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
    public UUID RainTexture { get; private set; } = new("980eb98e-4aba-449f-bbcf-039394c7f5dd");

    /// <summary>The picture each particle of snow carries.</summary>
    public UUID SnowTexture { get; private set; } = new("2ce3257b-3dbe-463c-87f4-e6d446c9f4f9");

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
/// A particle is a sheet: a large square that carries a picture of many streaks (rain) or flakes (snow) on a
/// transparent ground (the library textures WeatherRainSheet and WeatherSnowSheet), so a few hundred particles show
/// many thousands of drops. A viewer draws a particle with the follow-velocity flag as a square whose up edge lies along
/// the particle's velocity as seen from the camera (LLVOPartGroup::getGeometry in llvopartgroup.cpp), so the streaks in
/// the picture point along the fall wherever it leans.
/// </para>
/// <para>
/// The source is a cone above the avatar, 36 m from the avatar to where a sheet starts, opening up to about 57 degrees
/// from straight up (the viewer picks the angle evenly between the two, LLViewerPartSourceScript::update). The sheets
/// start 19 to 36 m up and fall straight down by acceleration, from rest and with no random speed, so every sheet falls
/// the way the wind leans it and all of them reach the ground between the avatar and about 30 m out, at every
/// distance in between. They are not stopped by a roof, as no viewer particle is.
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
    /// <param name="StartSize">The side of a sheet when it starts; it grows to <paramref name="EndSize"/>, so sizes are mixed.</param>
    /// <param name="Radius">Distance from the avatar at which a sheet starts.</param>
    /// <param name="Cone">The widest angle from straight up at which a sheet starts, in radians.</param>
    private sealed record Profile(
        float Share, float MaxAge, float Fall, float Lean, float MaxSlant, float StartSize, float EndSize,
        Vector3 Color, float StartAlpha, float EndAlpha, float Radius, float Cone, uint Flags, bool Snow);

    // The viewer's particle data flags (the LSL PSYS_PART_ values).
    private const uint InterpColor = 1;     // the colour runs from the start value to the end value over the particle's life
    private const uint InterpScale = 2;     // so does the size
    private const uint FollowVelocity = 32; // the sheet's up edge lies along its fall
    private const uint Emissive = 256;      // drawn at full brightness, not lit by the sky, so it shows under a dark one

    // Every size, age and speed below is a multiple of what the legacy particle block can hold (1/32 for a scale and an
    // angle, 1/256 for an age and a speed, 1/128 for an acceleration), so what the viewer reads is what is written here.
    // A viewer takes at most 4 m for a scale (MAX_PART_SCALE in llpartdata.cpp).
    //
    // A sheet starts up to Radius above the avatar's position and falls Fall * age^2 / 2. The viewer steps a particle by
    // up to 0.1 s, which loses about Fall * MaxAge * 0.05 of that. The fall has to end more than a metre below the feet of
    // the tallest avatar (about 1.2 m below its position); WeatherFallTests checks it.
    //
    // Each sheet fades in over its life (the colour runs from a low to the full opacity), so none shows up in mid air,
    // and grows (the size runs from the start to the end value), so near the ground the sheets are of mixed sizes.
    //
    // Rain: light grey-white streaks, lit by the sky, a slight lean. A thunderstorm keeps twice as many sheets alive,
    // falls faster, is darker and more opaque, and leans a lot and with the gusts. Snow: soft flakes, falling slowly, nearly
    // straight down.
    private static readonly Profile Rain = new(0.2f, 3.5f, -8f, 0.12f, 0.3f, 2.5f, 4f, new Vector3(0.92f, 0.94f, 0.97f), 0.45f, 0.7f, 36f, 1f, FollowVelocity, false);
    private static readonly Profile Storm = new(0.4f, 3f, -12f, 0.5f, 1f, 3f, 4f, new Vector3(0.8f, 0.83f, 0.88f), 0.55f, 0.9f, 36f, 1f, FollowVelocity, false);
    private static readonly Profile Snow = new(0.18f, 30f, -0.125f, 0.006f, 0.3f, 2f, 4f, new Vector3(1f, 1f, 1f), 0.6f, 1f, 36f, 1f, Emissive, true);

    /// <summary>A multiple of 1/256, as the block holds a rate in 8.8 fixed point; 0.1 would be read as 0.0977.</summary>
    private const float BurstRate = 0.125f;
    /// <summary>The block holds the particles of a burst in one byte.</summary>
    private const int MostPerBurst = 255;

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
        // Alive at once: particles per burst times the age over the burst interval. The profile's share of the cap is
        // what is kept alive. A burst of only a few is too coarse a step for a share of the cap (one sheet more or less
        // is a large part of a small count), so then one particle goes in each burst and the bursts are spaced to fit,
        // rounded up so it never passes the cap. A cap so small that even that is under half a sheet still shows half one.
        float budget = Math.Max(maxParticles * profile.Share, Math.Min(maxParticles, 0.5f));
        int perBurst = (int)Math.Min(MostPerBurst, MathF.Floor(budget * BurstRate / profile.MaxAge));
        float rate = BurstRate;
        if (perBurst < 4)
        {
            perBurst = 1;
            rate = MathF.Ceiling(profile.MaxAge / budget * 256f) / 256f;
        }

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
            BurstSpeedMax = 0f, // no random speed: every sheet falls the way the wind leans it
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
