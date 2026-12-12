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
/// particle is. The region's wind leans the fall: the viewer's own wind flag is a weak pull towards the wind, so the
/// wind at the avatar is also added to the acceleration, and the system is sent again when it changes.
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
        int PerBurst, float MaxAge, float Fall, float Lean, float Width, float Length, Vector3 Color, float Alpha, bool Fade);

    // Rain: thin streaks that fall fast. A thunderstorm has more of them, darker and faster. Snow: round, slow, soft.
    private static readonly Profile Rain = new(12, 1.15f, -20f, 0.9f, 0.03f, 0.6f, new Vector3(0.78f, 0.83f, 0.92f), 0.55f, false);
    private static readonly Profile Storm = new(30, 1.0f, -26f, 0.9f, 0.03f, 0.75f, new Vector3(0.62f, 0.67f, 0.78f), 0.6f, false);
    private static readonly Profile Snow = new(4, 7.5f, -0.55f, 0.06f, 0.12f, 0.12f, new Vector3(1f, 1f, 1f), 0.9f, true);

    private const float BurstRate = 0.1f;
    private const float BurstRadius = 12f;
    private const float ConeAngle = 0.7f; // about 40 degrees: a cap 9 to 12 m up and 8 m across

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
            rate = profile.MaxAge / maxParticles;
        }

        var system = new Primitive.ParticleSystem
        {
            CRC = 1,
            PartFlags = 0x02, // the angles are measured as the viewer's current definition has them
            Pattern = Primitive.ParticleSystem.SourcePattern.AngleCone,
            InnerAngle = 0f,
            OuterAngle = ConeAngle,
            BurstRadius = BurstRadius,
            BurstRate = rate,
            BurstPartCount = (byte)perBurst,
            BurstSpeedMin = 0f,
            BurstSpeedMax = 0f,
            PartMaxAge = profile.MaxAge,
            PartAcceleration = new Vector3(Lean(wind.X, profile), Lean(wind.Y, profile), profile.Fall),
            PartDataFlags = (Primitive.ParticleSystem.ParticleDataFlags)(profile.Fade ? 8 | 1 : 8 | 32),
            PartStartColor = new Color4(profile.Color.X, profile.Color.Y, profile.Color.Z, profile.Alpha),
            PartEndColor = new Color4(profile.Color.X, profile.Color.Y, profile.Color.Z, profile.Fade ? 0f : profile.Alpha),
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
