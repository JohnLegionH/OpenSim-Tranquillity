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

    /// <summary>The settings, or null when weather or its precipitation is not enabled.</summary>
    public static WeatherFallSettings Read(IConfig weather)
    {
        if (weather is null || !bool.TryParse(weather.GetString("enabled", "false"), out bool enabled) || !enabled)
            return null;
        if (bool.TryParse(weather.GetString("precipitation", "true"), out bool precipitation) && !precipitation)
            return null;

        return new WeatherFallSettings
        {
            MaxParticles = Math.Clamp(weather.GetInt("precipitation_max_particles", DefaultMaxParticles), 0, 4096),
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
/// The source is a sphere round the avatar: new particles start at a burst radius in a random direction and fall by
/// acceleration (a source has no offset). They are not stopped by a roof, as no viewer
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

    /// <param name="Share">The part of an avatar's particle cap this system keeps alive at once.</param>
    /// <param name="Lean">Sideways acceleration per metre per second of wind.</param>
    /// <param name="Radius">Distance from the avatar at which a particle starts, in a random direction.</param>
    /// <param name="Scatter">The most speed a particle is given along its start direction, so streaks differ a little.</param>
    private sealed record Profile(
        float Share, float MaxAge, float Fall, float Lean, float Width, float Length, Vector3 Color, float Alpha,
        float Radius, float Scatter, uint Flags);

    // The viewer's particle data flags (the LSL PSYS_PART_ values).
    private const uint FollowVelocity = 32; // a streak lies along its fall
    private const uint Emissive = 256;      // drawn at full brightness, not lit by the sky, so it shows under a dark one

    // Every size, age and speed below is a multiple of what the legacy particle block can hold (1/32 for a scale, 1/256
    // for an age and a speed, 1/128 for an acceleration), so what the viewer reads is what is written here.
    //
    // The fall is wide: particles start on a sphere round the avatar (the viewer's explode pattern, which picks a
    // direction evenly over the sphere) and fall straight down. Over a flat floor an even spread over a sphere gives a
    // landing density that is lowest under the avatar and about 1.8 times that at 30 m (a cone, the other pattern,
    // would be thickest under the avatar and thin at the edge). The half of the sphere below the avatar starts under
    // the ground and is never seen; that is the price of the even spread.
    //
    // A particle starts up to Radius above the avatar's position and falls Fall * age^2 / 2. The viewer steps a particle
    // by up to 0.1 s, which loses about Fall * MaxAge * 0.05 of that; the wind flag is not set, as the viewer's pull
    // towards the wind slows a particle by a tenth of its speed each second. The fall has to end more than a metre
    // below the feet of the tallest avatar (about 1.2 m below its position), also for a particle sent upwards at the
    // scatter speed; WeatherFallTests checks it.
    //
    // Rain: thin, long, grey-white, half transparent streaks, lit by the sky. A thunderstorm keeps about twice as many
    // alive, falls faster and has longer streaks. Snow: flakes large enough to see across a street, falling slowly.
    private static readonly Profile Rain = new(0.5f, 3.75f, -8f, 0.3f, 0.03125f, 2f, new Vector3(0.82f, 0.84f, 0.86f), 0.5f, 36f, 3f, FollowVelocity);
    private static readonly Profile Storm = new(1f, 3.5f, -10f, 0.4f, 0.03125f, 2.5f, new Vector3(0.75f, 0.77f, 0.8f), 0.5f, 36f, 4f, FollowVelocity);
    private static readonly Profile Snow = new(1f, 30f, -0.125f, 0.02f, 0.1875f, 0.1875f, new Vector3(1f, 1f, 1f), 0.9f, 36f, 0.5f, Emissive);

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
        // Alive at once: particles per burst times the age over the burst interval. The profile's share of the cap is
        // what is kept alive; when even one per burst is too many, bursts are further apart.
        float budget = maxParticles * profile.Share;
        int perBurst = (int)Math.Min(MostPerBurst, MathF.Floor(budget * BurstRate / profile.MaxAge));
        float rate = BurstRate;
        if (perBurst < 1)
        {
            perBurst = 1;
            rate = MathF.Ceiling(profile.MaxAge / budget * 256f) / 256f; // rounded up: never past the cap
        }

        var system = new Primitive.ParticleSystem
        {
            CRC = 1,
            Pattern = Primitive.ParticleSystem.SourcePattern.Explode,
            BurstRadius = profile.Radius,
            BurstRate = rate,
            BurstPartCount = (byte)perBurst,
            BurstSpeedMin = 0f,
            BurstSpeedMax = profile.Scatter,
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

    /// <summary>
    /// The sideways acceleration for a wind speed, rounded to a step of about 1/32 of the fall (under 2 degrees of
    /// lean), so a wind that wavers sends nothing and a gust sends only the new lean: the viewer keeps the live
    /// particles of a source whose age is unchanged and gives the next ones the new lean.
    /// </summary>
    private static float Lean(float wind, Profile profile)
    {
        float step = MathF.Max(MathF.Abs(profile.Fall) / 32f, 1f / 128f);
        return MathF.Round(wind * profile.Lean / step) * step;
    }
}
