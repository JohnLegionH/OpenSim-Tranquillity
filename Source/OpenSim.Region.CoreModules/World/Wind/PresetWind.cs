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
    public static float BaseSpeed(string preset) => 0f;

    /// <summary>The speed the state adds now, in m/s: the preset's speed, with its gusts, times the intensity now.</summary>
    public static float Speed(IWeatherState state) => 0f;
}
