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

/// <summary>The sound assets a weather preset plays, from the [Weather] section.</summary>
internal sealed class WeatherSoundSettings
{
    public static WeatherSoundSettings Read(IConfig weather) => null;
}

internal sealed class WeatherSounds
{
    public WeatherSounds(Scene scene, WeatherSoundSettings settings, Func<long> clockMs, Random random) { }
    public void Set(string preset) { }
    public void Tick() { }
    public void Leave(ScenePresence presence) { }
}
