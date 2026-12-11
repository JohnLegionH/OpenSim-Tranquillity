/*
 * Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System.Text;
using OpenMetaverse;
using OpenSim.Framework;

namespace OpenSim.Region.CoreModules.World.LightShare;

/// <summary>
/// A lightning flash in one viewer's sky, with nothing changed on the server and no object in the world.
/// <para>
/// A viewer blends a refetched environment over several seconds, so a flash is not sent that way. It is a partial
/// environment push (the PushExpEnvironment generic message, see LLEnvironment in the viewer's llenvironment.cpp):
/// with a transition time of zero the viewer sets the pushed sky values at once, over whatever sky it shows, and
/// ClearEnvironment with zero puts that sky back at once. The push is tied to an ID of our own, so clearing it
/// leaves an experience's environment alone. A viewer lists such pushes in its experience log.
/// </para>
/// </summary>
internal static class WeatherLightning
{
    private const string Method = "PushExpEnvironment";
    private static readonly UUID PushId = new("6f1d5c0a-3b7e-4f58-9a2d-8c4e7b1a9d30");

    // The viewer reads the first parameter alone, and a parameter holds 255 bytes: so the notation form of LLSD,
    // and the sky values in two messages. The viewer adds one push to the other.
    private static readonly byte[][] Close =
    {
        Push("'sunlight_color':[r3,r3,r3.4,r0],'cloud_color':[r0.9,r0.9,r1]"),
        Push(Haze("r2.4,r2.4,r2.7")),
    };

    private static readonly byte[][] Distant =
    {
        Push("'sunlight_color':[r1,r1,r1.2,r0],'cloud_color':[r0.4,r0.4,r0.46]"),
        Push(Haze("r1.1,r1.1,r1.25")),
    };

    private static readonly byte[] Cleared =
        Encoding.UTF8.GetBytes("{'action':'ClearEnvironment','action_data':{'transition_time':r0}}");

    public static void Flash(IClientAPI client, bool close)
    {
        foreach (byte[] message in close ? Close : Distant)
            Send(client, message);
    }

    public static void Clear(IClientAPI client) => Send(client, Cleared);

    // The second and third parameters are the object and parcel names the viewer logs.
    private static void Send(IClientAPI client, byte[] message)
        => client.SendGenericMessage(Method, PushId, new List<byte[]> { message, "Weather"u8.ToArray(), Array.Empty<byte>() });

    private static byte[] Push(string sky) => Encoding.UTF8.GetBytes(
        "{'action':'PushPartialEnvironment','action_data':{'transition_time':r0,'settings':{'sky':{" + sky + "}}}}");

    // The viewer replaces the whole haze map, so the thunderstorm sky's haze is repeated with the brighter ambient light.
    private static string Haze(string ambient)
        => "'legacy_haze':{'ambient':[" + ambient + "],'haze_density':r2,'haze_horizon':r0.5,"
            + "'density_multiplier':r0.0006,'distance_multiplier':r1.2}";
}
