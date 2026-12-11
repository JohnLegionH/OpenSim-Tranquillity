/*
 * Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using OpenSim.Region.Framework.Interfaces;

namespace OpenSim.Region.CoreModules.World.Wind;

/// <summary>The wind a weather preset adds to the region's own, worked out from the weather state when it is asked for.</summary>
public static class PresetWind
{
    /// <summary>The speed the named preset adds at intensity 1, in m/s; 0 for a name that is no preset.</summary>
    // The numbers were chosen for the weather each name describes.
    public static float BaseSpeed(string preset) => preset switch
    {
        "overcast" => 3f,
        "rain" => 6f,
        "thunderstorm" => 14f,
        "snow" => 2f,
        "desert" => 2f,
        "fog" => 1f,
        _ => 0f,
    };

    /// <summary>
    /// The speed the state adds now, in m/s: the preset's speed, with its gusts, times the intensity now. Takes no
    /// lock and allocates nothing, so a physics step may reach it.
    /// </summary>
    public static float Speed(IWeatherState state)
    {
        if (!state.Enabled)
            return 0f;

        WeatherSnapshot now = state.Current;
        float speed = BaseSpeed(now.State);
        if (speed == 0f)
            return 0f;

        long nowMs = state.NowMs;
        if (now.State == "thunderstorm")
            speed *= Gust(nowMs);
        return speed * now.IntensityAt(nowMs);
    }

    // A thunderstorm's gusts and lulls: two waves of unlike length, from 0.55 to 1.45 times the preset's speed.
    private static float Gust(long nowMs)
    {
        double turns = nowMs / 1000.0 * Math.Tau;
        return (float)(1.0 + 0.3 * Math.Sin(turns / 7.0) + 0.15 * Math.Sin(turns / 2.9));
    }
}
