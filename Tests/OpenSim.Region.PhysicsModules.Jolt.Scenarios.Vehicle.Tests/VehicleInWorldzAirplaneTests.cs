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
/// The harness airplane (VEHICLE_TYPE_AIRPLANE with its presets, from rest 40 m above level ground, motor &lt;15,0,0&gt; held for
/// the whole 15 s) under <c>[Jolt] VehicleBehaviour = InWorldz</c>, at 11 and 45 heartbeats a second: the speed it holds over the
/// last two seconds, its top speed on the way down, where it ends and that it ends on the ground. This is the harness run
/// iw-airplane, checked by tolerance here rather than by exact figures: the stock native gives slightly different figures on Intel
/// and AMD processors. Serial with the other native tests.
/// </summary>
[Collection(JoltNativeSerial.Name)]
public class VehicleInWorldzAirplaneTests
{
    private readonly ITestOutputHelper _out;
    public VehicleInWorldzAirplaneTests(ITestOutputHelper output) => _out = output;

    // Measured with the stock 1.3.0 native on Windows x64 and Linux x64, each on Intel and AMD processors:
    //   11 Hz: steady 14.968 m/s, top 23.913 m/s, ends at x 248.19 to 248.71 (256.11 with an earlier turn calculation), z 25.230 to 25.232;
    //   45 Hz: steady 15.002 m/s, top 23.882 m/s, ends at x 256.169, z 25.230.
    // The processors differ by 0.52 m in where it ends along x and by no more than 2 mm in height. The bounds allow 0.05 m/s in the
    // steady speed, 0.25 m/s in the top speed and 0.05 m in height either way; along x it must end between 246 and 258 m, having
    // flown the length of the course.
    private const float SteadyMargin = 0.05f;
    private const float TopMargin = 0.25f;
    private const float NearestEnd = 246f;
    private const float FarthestEnd = 258f;
    private const float HeightMargin = 0.05f;
    private const float EndHeight = 25.23f;

    [Theory]
    [InlineData(11.0, 14.968f, 23.913f)]
    [InlineData(45.0, 15.002f, 23.882f)]
    public void The_InWorldz_airplane_reaches_its_motor_speed_and_comes_down_where_it_did(double rate, float steady, float top)
    {
        var o = new HarnessOptions { RateHz = rate };
        o.Jolt["VehicleBehaviour"] = "InWorldz";

        Summary m = Harness.Harness.Run(Harness.Harness.Find("airplane"), o).Summary;

        _out.WriteLine($"InWorldz airplane, {rate} Hz: steady {m.SteadySpeed:0.000} m/s, top {m.TopSpeed:0.000} m/s, ends at x {m.End.X:0.000} z {m.End.Z:0.000}");
        Assert.Equal(0, m.NonFinite);
        Assert.InRange(m.SteadySpeed, steady - SteadyMargin, steady + SteadyMargin);
        Assert.InRange(m.TopSpeed, top - TopMargin, top + TopMargin);
        Assert.InRange(m.End.X, NearestEnd, FarthestEnd);
        Assert.InRange(m.End.Z, EndHeight - HeightMargin, EndHeight + HeightMargin);
    }
}
