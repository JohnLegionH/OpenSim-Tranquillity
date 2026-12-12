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
    public const int DefaultMaxParticles = 400;

    /// <summary>The most particles one avatar's viewer is asked to keep alive at once; 0 shows none.</summary>
    public int MaxParticles { get; private set; } = DefaultMaxParticles;

    /// <summary>The settings, or null when weather or its precipitation is not enabled.</summary>
    public static WeatherFallSettings Read(IConfig weather)
    {
        if (weather is null || !bool.TryParse(weather.GetString("enabled", "false"), out bool enabled) || !enabled)
            return null;
        if (bool.TryParse(weather.GetString("precipitation", "true"), out bool precipitation) && !precipitation)
            return null;

        return new WeatherFallSettings
        {
            MaxParticles = Math.Clamp(weather.GetInt("precipitation_max_particles", DefaultMaxParticles), 0, 1000),
        };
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
/// The source is a cone around the avatar's up axis with a burst radius: new particles start on a cap of a sphere
/// above the avatar and fall by acceleration (a source has no offset). They are not stopped by a roof, as no viewer
/// particle is. The region's wind leans the fall: the wind at the avatar is added to the particles' horizontal
/// acceleration, and the system is sent again when it changes. (The viewer's own wind flag is left off: it pulls a
/// particle only weakly towards the wind and slows its fall.)
/// </para>
/// </summary>
internal sealed class WeatherFall
{
    private const long CheckMs = 200;
    /// <summary>The wind at an avatar is read this often at most, so a changing wind does not send an update each frame.</summary>
    private const long WindCheckMs = 2000;
    /// <summary>The lean is rounded to this many metres per second squared, so a wind that wavers sends nothing.</summary>
    private const float LeanStep = 0.1f;

    private sealed record Profile(
        int PerBurst, float MaxAge, float Fall, float Lean, float Width, float Length, Vector3 Color, float Alpha,
        float Radius, float Cone, uint Flags);

    // The viewer's particle data flags (the LSL PSYS_PART_ values).
    private const uint FollowVelocity = 32; // a streak lies along its fall
    private const uint Emissive = 256;      // drawn at full brightness, not lit by the sky, so it shows under a dark one

    // Every size, age and angle below is a multiple of what the legacy particle block can hold (1/32 for a scale and an
    // angle, 1/256 for an age, 1/128 for an acceleration), so what the viewer reads is what is written here.
    //
    // A particle starts Radius * cos(angle) above the avatar's position and falls Fall * age^2 / 2. The viewer steps a
    // particle by up to 0.1 s, which loses about Fall * MaxAge * 0.05 of that; the wind flag is not set, as the
    // viewer's pull towards the wind slows a particle by a tenth of its speed each second. The fall has to end more
    // than a metre below the feet of the tallest avatar (about 1.2 m below its position); WeatherFallTests checks it.
    //
    // Rain: bright streaks along the fall, thick and long enough to read on a dark sky. A thunderstorm has more of
    // them, faster and longer. Snow: flakes large enough to see across a street, falling slowly.
    private static readonly Profile Rain = new(25, 1.25f, -24f, 0.9f, 0.0625f, 1.25f, new Vector3(0.85f, 0.9f, 1f), 0.8f, 12f, 1f, FollowVelocity | Emissive);
    private static readonly Profile Storm = new(44, 1.125f, -30f, 0.9f, 0.0625f, 1.5f, new Vector3(0.8f, 0.85f, 0.95f), 0.85f, 12f, 1f, FollowVelocity | Emissive);
    private static readonly Profile Snow = new(6, 8f, -0.35f, 0.06f, 0.1875f, 0.1875f, new Vector3(1f, 1f, 1f), 0.9f, 8f, 1f, Emissive);

    /// <summary>A multiple of 1/256, as the block holds a rate in 8.8 fixed point; 0.1 would be read as 0.0977.</summary>
    private const float BurstRate = 0.125f;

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
            Vector3 wind = m_scene.RequestModuleInterface<IWindModule>()?.WindSpeedAt(presence.AbsolutePosition) ?? Vector3.Zero;
            listener.Wanted = Build(profile, wind, m_settings.MaxParticles);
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

    private static byte[] Build(Profile profile, Vector3 wind, int maxParticles)
    {
        // Alive at once: particles per burst times the age over the burst interval. Past the cap, fewer per burst, and
        // when even one per burst is too many, bursts further apart.
        int perBurst = Math.Min(profile.PerBurst, (int)(maxParticles * BurstRate / profile.MaxAge));
        float rate = BurstRate;
        if (perBurst < 1)
        {
            perBurst = 1;
            rate = MathF.Ceiling(profile.MaxAge / maxParticles * 256f) / 256f; // rounded up: never past the cap
        }

        var system = new Primitive.ParticleSystem
        {
            CRC = 1,
            PartFlags = 0x02, // the angles are measured as the viewer's current definition has them
            Pattern = Primitive.ParticleSystem.SourcePattern.AngleCone,
            InnerAngle = 0f,
            OuterAngle = profile.Cone,
            BurstRadius = profile.Radius,
            BurstRate = rate,
            BurstPartCount = (byte)perBurst,
            BurstSpeedMin = 0f,
            BurstSpeedMax = 0f,
            PartMaxAge = profile.MaxAge,
            PartAcceleration = new Vector3(Lean(wind.X, profile), Lean(wind.Y, profile), profile.Fall),
            PartDataFlags = (Primitive.ParticleSystem.ParticleDataFlags)profile.Flags,
            PartStartColor = new Color4(profile.Color.X, profile.Color.Y, profile.Color.Z, profile.Alpha),
            PartEndColor = new Color4(profile.Color.X, profile.Color.Y, profile.Color.Z, profile.Alpha),
            PartStartScaleX = profile.Width,
            PartStartScaleY = profile.Length,
            PartEndScaleX = profile.Width,
            PartEndScaleY = profile.Length,
            BlendFuncSource = 7, // source alpha
            BlendFuncDest = 9,   // one minus source alpha
        };
        return system.GetBytes();
    }

    private static float Lean(float wind, Profile profile)
        => MathF.Round(wind * profile.Lean / LeanStep) * LeanStep;
}
