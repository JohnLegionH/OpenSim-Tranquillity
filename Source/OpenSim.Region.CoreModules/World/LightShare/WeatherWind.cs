/*
 * Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using OpenMetaverse;
using OpenSim.Region.Framework.Interfaces;
using OpenSim.Region.Framework.Scenes;

namespace OpenSim.Region.CoreModules.World.LightShare;

/// <summary>
/// The one wind the weather presets go by: the region's wind at the avatar, which is what a script's llWind gets (the
/// wind module's WindSpeed at the avatar's position, preset wind and weather volumes included) and what the wind
/// array sent to viewers is made from, so a flexible object, a script, the slant of the falling rain and the wind sound
/// all follow the same value.
/// </summary>
internal static class WeatherWind
{
    /// <summary>The wind at the avatar in m/s; zero when the region has no wind module.</summary>
    public static Vector3 At(Scene scene, ScenePresence presence)
    {
        IWindModule module = scene.RequestModuleInterface<IWindModule>();
        Vector3 position = presence.AbsolutePosition;
        if (module is null || !float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z))
            return Vector3.Zero;

        const float Limit = 1e6f; // as llWind does, so a position far outside the region still answers
        return module.WindSpeed(
            (int)MathF.Floor(Math.Clamp(position.X, -Limit, Limit)),
            (int)MathF.Floor(Math.Clamp(position.Y, -Limit, Limit)),
            (int)MathF.Floor(Math.Clamp(position.Z, -Limit, Limit)));
    }

    /// <summary>The speed along the ground, in m/s: the part of the wind that bends rain and that a person hears.</summary>
    public static float Horizontal(Vector3 wind) => MathF.Sqrt(wind.X * wind.X + wind.Y * wind.Y);
}
