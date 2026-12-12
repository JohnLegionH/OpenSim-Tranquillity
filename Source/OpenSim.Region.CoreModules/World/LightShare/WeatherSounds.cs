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

    /// <summary>Whether a thunderstorm's thunder is preceded by a flash of the sky.</summary>
    public bool Lightning { get; private set; } = true;

    /// <summary>The settings, or null when weather is not enabled: then nothing is played.</summary>
    public static WeatherSoundSettings Read(IConfig weather)
    {
        if (weather is null || !bool.TryParse(weather.GetString("enabled", "false"), out bool enabled) || !enabled)
            return null;

        var settings = new WeatherSoundSettings();
        settings.Lightning = !bool.TryParse(weather.GetString("lightning", "true"), out bool lightning) || lightning;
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
/// <para>
/// A lightning flash goes before each thunder (see <see cref="WeatherLightning"/>): shortly before a close one,
/// longer before a distant one. Only those sent the flash are sent its thunder.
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
    /// <summary>How long after its flash a strike is heard.</summary>
    private const long CloseDelayMs = 500;
    private const long DistantDelayMs = 3000;
    private const long FlashMs = 200;
    /// <summary>A flash is cleared a second time, should a resent flash have reached the viewer after the first clear.</summary>
    private const long SecondClearMs = 2000;
    private const float Gain = 1f;
    /// <summary>The gain of snow's wind loop while the wind at the avatar is under the strong-wind threshold: a quiet bed of sound.</summary>
    internal const float QuietGain = 0.25f;
    /// <summary>
    /// Snow plays its wind loop at full gain while the wind at the avatar is strong: from this speed along the ground, in
    /// m/s (a thunderstorm's preset wind is 14 with lulls to about 8, rain's 6, snow's own 2), and at <see cref="QuietGain"/>
    /// otherwise. Light snow is quiet, not silent.
    /// </summary>
    internal const float StrongWind = 8f;
    /// <summary>Once at full gain, the snow's wind loop goes quiet again only when the wind falls under this, so a wind about the threshold does not switch it back and forth.</summary>
    internal const float CalmWind = 6f;
    /// <summary>The wind at an avatar is read this often at most, for the preset whose wind sound follows the wind.</summary>
    private const long WindCheckMs = 1000;

    private sealed class Listener
    {
        public ScenePresence Presence;
        public UUID Loop;
        public float LoopGain;
        public long ResendAt;
        public long RepeatAt;
        /// <summary>The number of the last strike this viewer was shown.</summary>
        public int Struck;
        /// <summary>For a preset whose wind sound follows the wind: whether the wind at the avatar is strong, and when it is read next.</summary>
        public bool Windy;
        public long WindAt;
        /// <summary>When to clear the flash, and when to clear it again; 0 when there is nothing to clear.</summary>
        public long ClearAt;
        public long SecondClearAt;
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
    private bool m_windGated;
    private UUID m_repeated;
    private bool m_thunder;
    private long m_thunderAt;
    private bool m_close;
    private int m_strike;
    private bool m_flashed;
    private int m_uncleared;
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
            if (m_uncleared > 0)
                ClearFlashes(now); // every frame: a flash is shorter than the check interval
            if (now < m_checkAt)
                return;
            m_checkAt = now + CheckMs;

            string preset = m_preset;
            if (preset != m_playing)
                Change(preset, now);
            if (m_loop == UUID.Zero && m_repeated == UUID.Zero && !m_thunder && m_listeners.Count == 0)
                return;

            UUID thunder = UUID.Zero;
            bool flash = false;
            if (m_thunder && m_settings.Lightning && !m_flashed
                    && now >= m_thunderAt - (m_close ? CloseDelayMs : DistantDelayMs))
            {
                flash = m_flashed = true;
                m_strike++;
            }
            else if (m_thunder && now >= m_thunderAt)
            {
                thunder = m_close ? m_settings.CloseThunder : m_settings.DistantThunder;
            }
            bool close = m_close;
            // Only those shown a strike's flash hear it. 0: no flashes, everyone hears.
            int struck = thunder != UUID.Zero && m_settings.Lightning ? m_strike : 0;
            if (thunder != UUID.Zero)
                ScheduleThunder(now);

            var present = new HashSet<UUID>();
            m_scene.ForEachRootScenePresence(presence =>
            {
                if (presence.IsNPC || presence.IsInTransit)
                    return;
                present.Add(presence.UUID);
                Listener listener = Play(presence, now);
                // An avatar with a sky of its own keeps it, and only hears the strike.
                if (flash && presence.Environment is not null)
                    listener.Struck = m_strike;
                else if (flash)
                    Flash(listener, close, now);
                if (thunder != UUID.Zero && (struck == 0 || listener.Struck == struck))
                    Trigger(presence, thunder);
            });

            // Those no longer here: logged out, or gone without this region being told they left.
            foreach (UUID gone in m_listeners.Keys.Where(id => !present.Contains(id)).ToList())
            {
                if (m_listeners.Remove(gone, out Listener listener) && listener.ClearAt + listener.SecondClearAt != 0)
                    m_uncleared--;
            }
        }
    }

    /// <summary>The avatar is leaving the region: its viewer keeps the avatar, so the loop must be stopped.</summary>
    public void Leave(ScenePresence presence)
    {
        lock (m_lock)
        {
            if (m_listeners.Remove(presence.UUID, out Listener listener))
            {
                StopLoop(presence, listener);
                if (listener.ClearAt + listener.SecondClearAt != 0)
                {
                    WeatherLightning.Clear(presence.ControllingClient);
                    m_uncleared--;
                }
            }
        }
    }

    private void Change(string preset, long now)
    {
        m_playing = preset;
        m_windGated = preset == "snow";
        (m_loop, m_repeated, m_thunder) = preset switch
        {
            "rain" => (m_settings.Rain, UUID.Zero, false),
            "thunderstorm" => (m_settings.HeavyRain, m_settings.Wind, true),
            "snow" or "overcast" => (m_settings.Wind, UUID.Zero, false),
            _ => (UUID.Zero, UUID.Zero, false),
        };
        ScheduleThunder(now);
        foreach (Listener listener in m_listeners.Values)
        {
            listener.Windy = false;
            listener.WindAt = 0;
            listener.RepeatAt = now;
            if (listener.ClearAt != 0)
                listener.ClearAt = now; // a flash does not outlast its storm
        }
        if (m_uncleared > 0)
            ClearFlashes(now);
    }

    private void ScheduleThunder(long now)
    {
        m_thunderAt = now + NextThunder();
        m_close = m_random.NextDouble() < CloseThunderShare;
        m_flashed = false;
    }

    private void Flash(Listener listener, bool close, long now)
    {
        if (listener.ClearAt + listener.SecondClearAt == 0)
            m_uncleared++;
        WeatherLightning.Flash(listener.Presence.ControllingClient, close);
        listener.Struck = m_strike;
        listener.ClearAt = now + FlashMs;
        listener.SecondClearAt = now + SecondClearMs;
    }

    private void ClearFlashes(long now)
    {
        foreach (Listener listener in m_listeners.Values)
        {
            if (listener.ClearAt != 0 && now >= listener.ClearAt)
            {
                WeatherLightning.Clear(listener.Presence.ControllingClient);
                listener.ClearAt = 0;
            }
            else if (listener.ClearAt == 0 && listener.SecondClearAt != 0 && now >= listener.SecondClearAt)
            {
                WeatherLightning.Clear(listener.Presence.ControllingClient);
                listener.SecondClearAt = 0;
                m_uncleared--;
            }
        }
    }

    private long NextThunder() => m_random.Next(ThunderMinMs, ThunderMaxMs + 1);

    private Listener Play(ScenePresence presence, long now)
    {
        if (!m_listeners.TryGetValue(presence.UUID, out Listener listener) || listener.Presence != presence)
        {
            if (listener is not null && listener.ClearAt + listener.SecondClearAt != 0)
                m_uncleared--; // the viewer that was flashed is gone
            m_listeners[presence.UUID] = listener = new Listener { Presence = presence, RepeatAt = now };
        }

        UUID loop = m_loop;
        float gain = m_windGated ? GainInTheWind(presence, listener, now) : Gain;
        if (listener.Loop != loop)
        {
            StopLoop(presence, listener);
            if (loop != UUID.Zero)
            {
                StartLoop(presence, loop, gain);
                listener.Loop = loop;
                listener.LoopGain = gain;
                listener.ResendAt = now + ResendMs;
            }
        }
        else if (loop != UUID.Zero && listener.LoopGain != gain)
        {
            // The same loop, louder or quieter: it is sent again with the new gain and not stopped, so it keeps playing.
            StartLoop(presence, loop, gain);
            listener.LoopGain = gain;
        }
        else if (listener.ResendAt != 0 && now >= listener.ResendAt)
        {
            if (loop != UUID.Zero)
                StartLoop(presence, loop, listener.LoopGain);
            listener.ResendAt = 0;
        }

        if (m_repeated != UUID.Zero && now >= listener.RepeatAt)
        {
            Trigger(presence, m_repeated);
            listener.RepeatAt = now + RepeatMs;
        }

        return listener;
    }

    /// <summary>
    /// The gain of the loop of a preset whose volume follows the wind: full while the wind at this avatar is strong, quiet
    /// otherwise. The wind is the one the falling rain leans with and a script's llWind returns.
    /// </summary>
    private float GainInTheWind(ScenePresence presence, Listener listener, long now)
    {
        if (now >= listener.WindAt)
        {
            listener.WindAt = now + WindCheckMs;
            float speed = WeatherWind.Horizontal(WeatherWind.At(m_scene, presence));
            listener.Windy = speed >= (listener.Windy ? CalmWind : StrongWind);
        }
        return listener.Windy ? Gain : QuietGain;
    }

    private static void StartLoop(ScenePresence presence, UUID sound, float gain)
    {
        // The avatar's own full updates (sent when its falling rain changes) name the loop and its gain, or they would
        // remove it or set it back to full.
        presence.OwnViewerLoopSound = sound;
        presence.OwnViewerLoopGain = gain;
        presence.ControllingClient.SendPlayAttachedSound(
            sound, presence.UUID, presence.UUID, gain, (byte)SoundFlags.Loop);
    }

    private static void StopLoop(ScenePresence presence, Listener listener)
    {
        if (listener.Loop == UUID.Zero)
            return;
        presence.OwnViewerLoopSound = UUID.Zero;
        presence.OwnViewerLoopGain = 1f;
        presence.ControllingClient.SendPlayAttachedSound(
            UUID.Zero, presence.UUID, presence.UUID, 0f, (byte)SoundFlags.Stop);
        listener.Loop = UUID.Zero;
        listener.LoopGain = 0f;
        listener.ResendAt = 0;
    }

    private void Trigger(ScenePresence presence, UUID sound)
        => presence.ControllingClient.SendTriggeredSound(sound, presence.UUID, presence.UUID, UUID.Zero,
            m_scene.RegionInfo.RegionHandle, presence.AbsolutePosition, Gain);
}
