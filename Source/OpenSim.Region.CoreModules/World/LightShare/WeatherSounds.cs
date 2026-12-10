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

/// <summary>
/// The sound assets a weather preset plays, from the [Weather] section. The defaults are assets of the default
/// library; an ID left empty, or all zeros, is silent.
/// </summary>
internal sealed class WeatherSoundSettings
{
    public UUID Rain { get; private set; } = new("45feb3f1-a9f6-4e63-ae0f-f82c5baa53e8");
    public UUID HeavyRain { get; private set; } = new("53f25ff7-2fb0-4a52-98b5-5c860d81e60f");
    public UUID Wind { get; private set; } = new("3a9c8b9c-9c0e-434b-8ec2-3b3bf48da744");
    public UUID DistantThunder { get; private set; } = new("208ee12c-0999-4536-afad-21374c420965");
    public UUID CloseThunder { get; private set; } = new("3bdcade0-5871-4fa4-a58c-3c30026b3e4c");

    /// <summary>The settings, or null when weather is not enabled: then nothing is played.</summary>
    public static WeatherSoundSettings Read(IConfig weather)
    {
        if (weather is null || !bool.TryParse(weather.GetString("enabled", "false"), out bool enabled) || !enabled)
            return null;

        var settings = new WeatherSoundSettings();
        settings.Rain = Id(weather, "sound_rain", settings.Rain);
        settings.HeavyRain = Id(weather, "sound_heavy_rain", settings.HeavyRain);
        settings.Wind = Id(weather, "sound_wind", settings.Wind);
        settings.DistantThunder = Id(weather, "sound_thunder_distant", settings.DistantThunder);
        settings.CloseThunder = Id(weather, "sound_thunder_close", settings.CloseThunder);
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
/// Plays a weather preset's sounds to the avatars in the region, with no object in the world.
/// <para>
/// The main loop (rain, or wind) is a looping sound attached to each avatar itself, sent only to that avatar's
/// viewer, so it is seamless and follows them. A viewer holds one attached sound per object, so the second loop of
/// a thunderstorm (wind) is sent as a one-shot at the avatar's position each time the last one is ending. Thunder
/// is a one-shot too. Each frame the avatars present are compared with what each was last sent, which covers
/// those who arrive after the preset was set.
/// </para>
/// </summary>
internal sealed class WeatherSounds
{
    private const long CheckMs = 200;
    /// <summary>Between repeats of the second loop: just under the 10 s that is the longest sound a viewer takes.</summary>
    private const long RepeatMs = 9800;
    /// <summary>The loop is sent a second time this long after the first, for a viewer that was not ready.</summary>
    private const long ResendMs = 10_000;
    private const int ThunderMinMs = 8000;
    private const int ThunderMaxMs = 30_000;
    private const double CloseThunderShare = 0.2;
    private const float Gain = 1f;

    private sealed class Listener
    {
        public ScenePresence Presence;
        public UUID Loop;
        public long ResendAt;
        public long RepeatAt;
    }

    private readonly Scene m_scene;
    private readonly WeatherSoundSettings m_settings;
    private readonly Func<long> m_clock;
    private readonly Random m_random;
    private readonly object m_lock = new();
    private readonly Dictionary<UUID, Listener> m_listeners = new();

    private volatile string m_preset;
    private string m_playing;
    private UUID m_loop;
    private UUID m_repeated;
    private bool m_thunder;
    private long m_thunderAt;
    private long m_checkAt;

    public WeatherSounds(Scene scene, WeatherSoundSettings settings, Func<long> clockMs, Random random)
    {
        m_scene = scene;
        m_settings = settings;
        m_clock = clockMs;
        m_random = random;
    }

    /// <summary>The preset to be heard from the next check on; null for silence.</summary>
    public void Set(string preset) => m_preset = preset;

    public void Tick()
    {
        lock (m_lock)
        {
            long now = m_clock();
            if (now < m_checkAt)
                return;
            m_checkAt = now + CheckMs;

            string preset = m_preset;
            if (preset != m_playing)
                Change(preset, now);
            if (m_loop == UUID.Zero && m_repeated == UUID.Zero && !m_thunder && m_listeners.Count == 0)
                return;

            UUID thunder = UUID.Zero;
            if (m_thunder && now >= m_thunderAt)
            {
                m_thunderAt = now + NextThunder();
                thunder = m_random.NextDouble() < CloseThunderShare ? m_settings.CloseThunder : m_settings.DistantThunder;
            }

            var present = new HashSet<UUID>();
            m_scene.ForEachRootScenePresence(presence =>
            {
                if (presence.IsNPC || presence.IsInTransit)
                    return;
                present.Add(presence.UUID);
                Play(presence, thunder, now);
            });

            // Those no longer here: logged out, or gone without this region being told they left.
            foreach (UUID gone in m_listeners.Keys.Where(id => !present.Contains(id)).ToList())
                m_listeners.Remove(gone);
        }
    }

    /// <summary>The avatar is leaving the region: its viewer keeps the avatar, so the loop must be stopped.</summary>
    public void Leave(ScenePresence presence)
    {
        lock (m_lock)
        {
            if (m_listeners.Remove(presence.UUID, out Listener listener))
                StopLoop(presence, listener);
        }
    }

    private void Change(string preset, long now)
    {
        m_playing = preset;
        (m_loop, m_repeated, m_thunder) = preset switch
        {
            "rain" => (m_settings.Rain, UUID.Zero, false),
            "thunderstorm" => (m_settings.HeavyRain, m_settings.Wind, true),
            "snow" or "overcast" => (m_settings.Wind, UUID.Zero, false),
            _ => (UUID.Zero, UUID.Zero, false),
        };
        m_thunderAt = now + NextThunder();
        foreach (Listener listener in m_listeners.Values)
            listener.RepeatAt = now;
    }

    private long NextThunder() => m_random.Next(ThunderMinMs, ThunderMaxMs + 1);

    private void Play(ScenePresence presence, UUID thunder, long now)
    {
        if (!m_listeners.TryGetValue(presence.UUID, out Listener listener) || listener.Presence != presence)
            m_listeners[presence.UUID] = listener = new Listener { Presence = presence, RepeatAt = now };

        if (listener.Loop != m_loop)
        {
            StopLoop(presence, listener);
            if (m_loop != UUID.Zero)
            {
                StartLoop(presence, m_loop);
                listener.Loop = m_loop;
                listener.ResendAt = now + ResendMs;
            }
        }
        else if (listener.ResendAt != 0 && now >= listener.ResendAt)
        {
            if (m_loop != UUID.Zero)
                StartLoop(presence, m_loop);
            listener.ResendAt = 0;
        }

        if (m_repeated != UUID.Zero && now >= listener.RepeatAt)
        {
            Trigger(presence, m_repeated);
            listener.RepeatAt = now + RepeatMs;
        }

        if (thunder != UUID.Zero)
            Trigger(presence, thunder);
    }

    private static void StartLoop(ScenePresence presence, UUID sound)
        => presence.ControllingClient.SendPlayAttachedSound(
            sound, presence.UUID, presence.UUID, Gain, (byte)SoundFlags.Loop);

    private static void StopLoop(ScenePresence presence, Listener listener)
    {
        if (listener.Loop == UUID.Zero)
            return;
        presence.ControllingClient.SendPlayAttachedSound(
            UUID.Zero, presence.UUID, presence.UUID, 0f, (byte)SoundFlags.Stop);
        listener.Loop = UUID.Zero;
        listener.ResendAt = 0;
    }

    private void Trigger(ScenePresence presence, UUID sound)
        => presence.ControllingClient.SendTriggeredSound(sound, presence.UUID, presence.UUID, UUID.Zero,
            m_scene.RegionInfo.RegionHandle, presence.AbsolutePosition, Gain);
}
