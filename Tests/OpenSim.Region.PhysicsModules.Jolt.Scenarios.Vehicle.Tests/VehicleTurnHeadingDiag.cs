/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 *
 * Diagnostic only, never for merge.
 */

using OpenMetaverse;
using OpenSim.Region.PhysicsModules.Jolt.Harness;
using Xunit;
//XUNIT2 using Xunit.Abstractions;

namespace OpenSim.Region.PhysicsModules.Jolt.Tests;

[Collection(JoltNativeSerial.Name)]
public class VehicleTurnHeadingDiag
{
    private readonly ITestOutputHelper _out;
    public VehicleTurnHeadingDiag(ITestOutputHelper output) => _out = output;

    private const double Rad = 180.0 / Math.PI;
    public const int Starts = 32;

    // The same starts as the one-point share diagnostic: start i moves the car (dx, dy) metres; start 0 is the scenario's place.
    public static (float X, float Y) Offset(int i)
    {
        if (i == 0)
            return (0f, 0f);
        double a = i * 0.6180339887498949 % 1.0, b = i * 0.7548776662466927 % 1.0;
        return ((float)(0.1 * (a - 0.5)), (float)(0.1 * (b - 0.5)));
    }

    private static RunResult Run(string scenario, string behaviour, double physicsRate, float hold, float duration, float dx, float dy)
    {
        var o = new HarnessOptions { RateHz = 11.0, PhysicsRateHz = physicsRate, Hold = hold, Duration = duration, StartOffsetX = dx, StartOffsetY = dy };
        o.Jolt["VehicleBehaviour"] = behaviour;
        return Harness.Harness.Run(Harness.Harness.Find(scenario), o);
    }

    private static double HeadingDegrees(Sample s) => Harness.Harness.Heading(s.Rotation) * Rad;

    // As VehicleTurnFrictionTests.HeadingAt.
    private static double HeadingAt(RunResult r, double t)
    {
        double turned = 0, prev = HeadingDegrees(r.Samples[0]);
        foreach (Sample s in r.Samples)
        {
            double h = HeadingDegrees(s), d = h - prev;
            while (d > 180) d -= 360;
            while (d < -180) d += 360;
            turned += d;
            prev = h;
            if (s.T >= t)
                break;
        }
        return HeadingDegrees(r.Samples[0]) + turned;
    }

    [Theory]
    [InlineData("InWorldz", 0.0)]
    [InlineData("InWorldz", 45.0)]
    [InlineData("SecondLife", 0.0)]
    [InlineData("SecondLife", 45.0)]
    public void Starts_Heading(string behaviour, double physicsRate)
    {
        for (int i = 0; i < Starts; i++)
        {
            (float dx, float dy) = Offset(i);
            RunResult c = Run("carturn", behaviour, physicsRate, 3f, 8f, dx, dy);
            RunResult m = Run("mouselook-turn", behaviour, physicsRate, 16f, 20f, dx, dy);
            double err8 = HeadingDegrees(m.Samples.First(s => s.T >= 8.0)) - 90.0, err16 = HeadingDegrees(m.Samples.First(s => s.T >= 16.0)) - 90.0;
            _out.WriteLine($"head8 {behaviour} {physicsRate} {i} {HeadingAt(c, 1.0):0.000} {HeadingAt(c, 2.0):0.000} {HeadingAt(c, 8.0):0.000} {err8:0.000} {err16:0.000}");
        }
    }
}
