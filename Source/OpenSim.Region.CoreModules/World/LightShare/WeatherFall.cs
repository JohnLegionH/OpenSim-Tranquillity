/*
 * Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using Nini.Config;
using OpenMetaverse;
using OpenSim.Region.Framework.Scenes;

namespace OpenSim.Region.CoreModules.World.LightShare;

/// <summary>The [Weather] settings of falling rain and snow.</summary>
internal sealed class WeatherFallSettings
{
    /// <summary>
    /// A viewer keeps one count of particles for everything it draws (the viewer's RenderMaxPartCount setting,
    /// 4096 by default and at most 8192) and thins new emission above 90% of it, which is 3686 by default. One
    /// avatar's rain or snow is kept to 3000 at most, so about 680 are left under that point for the ordinary
    /// particles of a region.
    /// </summary>
    public const int DefaultMaxParticles = 3000;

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
/// One particle is one streak of rain or one flake of snow, drawn with the viewer's own default particle picture (the
/// system names no texture). A viewer draws a particle with the follow-velocity flag as a rectangle whose up edge lies
/// along the particle's velocity as seen from the camera (LLVOPartGroup::getGeometry in llvopartgroup.cpp), so a rain
/// streak points along the fall wherever it leans, and the width and length of the particle are the streak's.
/// </para>
/// <para>
/// The source is a cone above the avatar (the viewer picks the angle evenly between the two, and the side evenly round,
/// LLViewerPartSourceScript::update): particles start at <c>Radius</c> from the avatar, up to <c>Cone</c> from straight
/// up, and fall by acceleration with no start speed. The cone is wide, so the fall reaches about as far along the ground
/// as its highest start is high (about 14.5 m for rain from 16 m, about 8.5 m for snow from 9.7 m), and landings come
/// down at every distance out to that, thinning outwards only as a ring's area grows. Particles are not stopped by a
/// roof, as no viewer particle is. The age is the shortest that carries the highest start to more than a metre below
/// the feet, so little of a particle's life is spent under the ground, where it still counts against the viewer's limit.
/// </para>
/// <para>
/// Centred on the avatar: a particle that starts at rest and leans is carried sideways by the lean times the height it
/// falls, and the source sits on the avatar so the start pattern cannot be moved against the wind. So the lean is kept
/// small (see <c>MaxSlant</c> of each profile): the farthest landings upwind and downwind then differ by less than 2 m
/// and the middle of the landings is within about 1.6 m of the avatar. The streaks still slant with the wind, by a few
/// degrees; what is given up is the strong lean a thunderstorm had.
/// </para>
/// <para>
/// Keeping up with an avatar that walks: the fall is released where the avatar is when each particle starts, so the
/// middle of what reaches the ground is behind a walker by the speed times the fall time. The fall times are short
/// (about 2 s for rain, 1.7 s for a thunderstorm) and the patch wide enough that a walker at the server's normal speed has
/// particles around it at every height. Snow falls slowly (about 8 s from its highest start), so a walker is soon ahead of
/// the flakes that land and has around it the ones just released. A runner is left with fewer, and an avatar in flight
/// outruns the fall; the source sends only what is relative to the avatar's position when released.
/// </para>
/// <para>
/// The particles are released at the shortest interval the viewer allows, a few at a time, never in batches. One wind
/// decides the lean: the region's wind at the avatar (see <see cref="WeatherWind"/>), added to the horizontal
/// acceleration, and the system is sent again when it changes. A particle that starts at rest and accelerates evenly in
/// both directions keeps the same slant for its whole fall. (The viewer's own wind flag is left off: it pulls a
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
    /// <param name="MaxSlant">The most the fall leans, as sideways over downward acceleration (1 is 45 degrees).</param>
    /// <param name="Width">The streak's width (a flake's side).</param>
    /// <param name="Length">The streak's length (a flake's side).</param>
    /// <param name="Radius">Distance from the avatar at which a particle starts.</param>
    /// <param name="Cone">The widest angle from straight up at which a particle starts, in radians.</param>
    private sealed record Profile(
        float Share, float Fall, float Lean, float MaxSlant, float Width, float Length,
        Vector3 Color, float Alpha, float Radius, float Cone, uint Flags);

    // The viewer's particle data flags (the LSL PSYS_PART_ values).
    private const uint FollowVelocity = 32; // a streak lies along its fall
    private const uint Emissive = 256;      // drawn at full brightness, not lit by the sky, so it shows under a dark one

    // Every size, angle and acceleration below is a multiple of what the legacy particle block can hold (1/32 for a scale
    // and an angle, 1/128 for an acceleration), so what the viewer reads is what is written here. A viewer takes at most
    // 4 m for a scale (MAX_PART_SCALE in llpartdata.cpp).
    //
    // A particle starts up to Radius above the avatar's position and falls Fall * age^2 / 2. The viewer steps a particle
    // by up to 0.1 s (see AgeFor); the fall has to end more than a metre below the feet of the tallest avatar (about
    // 1.2 m below its position), which WeatherFallTests checks.
    //
    // Rain: thin light grey-white streaks, lit by the sky, a slight lean. A thunderstorm keeps about three quarters more
    // alive, falls faster, has longer and darker streaks, and leans a little more. Snow: flakes large enough to see across
    // a street, nearly straight down, falling slowly.
    //
    // Rain and thunderstorm start up to 16 m above the ground (radius 15 plus the avatar's height above its feet) in a
    // cone of 1.3125 rad, and land out to 15 * sin(1.3125) = 14.5 m.
    //
    // Snow starts up to 9.7 m above the ground (radius 8.5 plus 1.2) in a cone of 1.5625 rad (90 degrees less 1/32 rad) and
    // lands out to 8.5 m. It falls from rest at 0.3125 m/s^2, so the highest flake takes sqrt(2 * 9.7 / 0.3125) = 7.9 s
    // and lands at sqrt(2 * 9.7 * 0.3125) = 2.5 m/s; lower starts take less. A start at rest reaches no farther than it
    // starts high, so a slower fall cannot be wider, and the flakes' count is set by the density instead of the cap:
    // 1800 over 8.5 m is 7.9 per square metre of ground, the density of the fall of 2460 over 9.9 m that read as snow.
    private static readonly Profile Rain = new(0.55f, -8f, 0.05f, 0.0625f, 0.0625f, 0.875f, new Vector3(0.92f, 0.94f, 0.97f), 0.65f, 15f, 1.3125f, FollowVelocity);
    private static readonly Profile Storm = new(1f, -12f, 0.1f, 0.1f, 0.0625f, 1.125f, new Vector3(0.88f, 0.9f, 0.94f), 0.65f, 15f, 1.3125f, FollowVelocity);
    private static readonly Profile Snow = new(0.6f, -0.3125f, 0.004f, 0.0625f, 0.1875f, 0.1875f, new Vector3(1f, 1f, 1f), 0.9f, 8.5f, 1.5625f, Emissive);

    /// <summary>
    /// The viewer refuses a burst interval under 0.01 s (LLPartSysData in llpartdata.cpp) and the block counts it in 1/256 s,
    /// so the shortest is 3/256 s. A burst holds at most 255 particles (one byte).
    /// </summary>
    private const int TicksPerSecond = 256;
    private const int FewestTicks = 3;
    private const int MostPerBurst = 255;

    /// <summary>The tallest avatar's feet below its position, the distance below the feet a particle must reach, and a little to spare.</summary>
    private const double FeetBelow = 1.2, BelowTheFeet = 1.0, Margin = 0.8;
    /// <summary>The viewer steps a particle by at most this long (LLViewerPartSim::updateSimulation clamps dt to 0.1 s).</summary>
    private const double ViewerStep = 0.1;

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

    /// <summary>
    /// The shortest age, a multiple of 1/256 s, after which the highest start has fallen more than a metre below the
    /// feet of the tallest avatar, with a little to spare. The viewer steps a particle by up to 0.1 s, position first and
    /// then velocity, so after n steps it has fallen |a| * 0.1^2 * n(n-1)/2.
    /// </summary>
    private static float AgeFor(Profile profile)
    {
        double need = profile.Radius + FeetBelow + BelowTheFeet + Margin;
        int steps = 2;
        while (Math.Abs(profile.Fall) * ViewerStep * ViewerStep * steps * (steps - 1) / 2 < need)
            steps++;
        // A little over a whole number of steps, so the viewer takes that many and not one fewer.
        return (float)(Math.Ceiling((steps * ViewerStep + 0.005) * TicksPerSecond) / TicksPerSecond);
    }

    private static byte[] Build(Profile profile, Vector3 wind, int maxParticles)
    {
        // Alive at once: particles per burst times the age over the burst interval. The profile's share of the cap is what
        // is kept alive, and never more than the cap. The particles are released at the shortest interval the viewer
        // allows, in the fewest per burst that reach the count, so they do not come in batches. The interval is a whole
        // number of 1/256 s (the block's step). A cap so small that even one burst of one is under half a particle still
        // shows half one.
        float age = AgeFor(profile);
        float budget = Math.Min(Math.Max(maxParticles * profile.Share, Math.Min(maxParticles, 0.5f)), maxParticles);
        // For each size of burst, the interval that gives the count nearest the wanted one. Of those within 3% of it, the
        // shortest interval is taken (the smoothest release); when none is that close (a small cap), the nearest.
        int perBurst = 1, ticks = 65535;
        float bestError = float.MaxValue;
        bool close = false;
        for (int count = 1; count <= MostPerBurst; count++)
        {
            int step = Math.Clamp((int)MathF.Round(count * age * TicksPerSecond / budget), FewestTicks, 65535);
            float alive = count * age * TicksPerSecond / step;
            if (alive > maxParticles)
                continue;
            float error = MathF.Abs(alive - budget);
            bool near = error <= 0.03f * budget;
            if (near ? !close || step < ticks || step == ticks && error < bestError : !close && error < bestError)
            {
                close |= near;
                bestError = error;
                perBurst = count;
                ticks = step;
            }
        }
        while (ticks < 65535 && perBurst * age * TicksPerSecond / ticks > maxParticles)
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
            BurstSpeedMax = 0f,
            PartMaxAge = age,
            PartAcceleration = new Vector3(leanX, leanY, profile.Fall),
            PartDataFlags = (Primitive.ParticleSystem.ParticleDataFlags)profile.Flags,
            PartStartColor = new Color4(profile.Color.X, profile.Color.Y, profile.Color.Z, profile.Alpha),
            PartEndColor = new Color4(profile.Color.X, profile.Color.Y, profile.Color.Z, profile.Alpha),
            PartStartScaleX = profile.Width,
            PartStartScaleY = profile.Length,
            PartEndScaleX = profile.Width,
            PartEndScaleY = profile.Length,
            // No texture: the viewer draws its own default particle picture.
            BlendFuncSource = 7, // source alpha
            BlendFuncDest = 9,   // one minus source alpha
        };
        return system.GetBytes();
    }

    /// <summary>
    /// The sideways acceleration for a wind: the wind's horizontal vector times the profile's lean, kept to the profile's
    /// greatest slant, and rounded to a step of 1/64 of the fall (under 1 degree of lean), so a wind that wavers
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
        float step = MathF.Max(MathF.Abs(profile.Fall) / 64f, 1f / 128f);
        return (MathF.Round(x / step) * step, MathF.Round(y / step) * step);
    }
}
