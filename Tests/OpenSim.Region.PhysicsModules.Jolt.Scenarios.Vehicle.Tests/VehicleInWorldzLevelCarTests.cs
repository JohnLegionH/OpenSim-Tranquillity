/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using OpenSim.Region.PhysicsModules.Jolt.Harness;
using Xunit;

namespace OpenSim.Region.PhysicsModules.Jolt.Tests;

/// <summary>
/// The harness car (VEHICLE_TYPE_CAR with its presets only) on level ground under <c>[Jolt] VehicleBehaviour = InWorldz</c>:
/// motor &lt;8,0,0&gt; held for 3 s from rest, then released. The speed it holds over the last second of the key and the time it
/// takes to come to rest after the release, at 11 and 45 heartbeats a second. This is the harness run iw-car-pad, checked by
/// tolerance here rather than by exact figures: the stock native gives slightly different figures on Intel and AMD processors.
/// Serial with the other native tests.
/// </summary>
[Collection(JoltNativeSerial.Name)]
public class VehicleInWorldzLevelCarTests
{
    private readonly ITestOutputHelper _out;
    public VehicleInWorldzLevelCarTests(ITestOutputHelper output) => _out = output;

    // Measured with the stock 1.3.0 native on Windows x64 and Linux x64, each on Intel and AMD processors:
    //   11 Hz: steady 7.607 to 7.608 m/s, at rest 3.182 s after the release;
    //   45 Hz: steady 7.623 m/s, at rest 3.222 s after the release.
    // The processors differ by at most 0.001 m/s in the steady speed and not at all in the rest time. The bounds allow 0.05 m/s
    // and 0.1 s (about one 11 Hz heartbeat) either way.
    private const float SpeedMargin = 0.05f;
    private const double RestMargin = 0.1;

    [Theory]
    [InlineData(11.0, 7.607f, 3.182)]
    [InlineData(45.0, 7.623f, 3.222)]
    public void The_InWorldz_car_on_level_ground_holds_its_speed_and_comes_to_rest(double rate, float steady, double rest)
    {
        var o = new HarnessOptions { RateHz = rate, SlopeDeg = 0f };
        o.Jolt["VehicleBehaviour"] = "InWorldz";

        Summary m = Harness.Harness.Run(Harness.Harness.Find("car"), o).Summary;

        _out.WriteLine($"InWorldz car, level, {rate} Hz: steady {m.SteadySpeed:0.000} m/s, at rest {m.TimeToRest:0.000} s after the release");
        Assert.Equal(0, m.NonFinite);
        Assert.InRange(m.SteadySpeed, steady - SpeedMargin, steady + SpeedMargin);
        Assert.InRange(m.TimeToRest, rest - RestMargin, rest + RestMargin);
    }
}
