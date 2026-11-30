/* Diagnostic only, never for merge. */

using System.Collections.Concurrent;
using OpenMetaverse;
using OpenSim.Region.PhysicsModules.Jolt.Backend;
using OpenSim.Region.PhysicsModules.Jolt.Harness;
using Xunit;
using Xunit.Abstractions;

namespace OpenSim.Region.PhysicsModules.Jolt.Tests;

[Collection(JoltNativeSerial.Name)]
public class VehicleTurnShareDiag
{
    private readonly ITestOutputHelper _out;
    public VehicleTurnShareDiag(ITestOutputHelper output) => _out = output;

    public const int Starts = 32;

    // Start i: the car moved (dx, dy) metres from the scenario's own place; start 0 is the scenario's place.
    public static (float X, float Y) Offset(int i)
    {
        if (i == 0)
            return (0f, 0f);
        double a = i * 0.6180339887498949 % 1.0, b = i * 0.7548776662466927 % 1.0;
        return ((float)(0.1 * (a - 0.5)), (float)(0.1 * (b - 0.5)));
    }

    [Theory]
    [InlineData("InWorldz", 0.0)]
    [InlineData("InWorldz", 45.0)]
    [InlineData("SecondLife", 0.0)]
    [InlineData("SecondLife", 45.0)]
    public void Starts_PerStart(string behaviour, double physicsRate)
    {
        for (int i = 0; i < Starts; i++)
        {
            (float dx, float dy) = Offset(i);
            var steps = new ConcurrentDictionary<long, bool>();
            JoltPhysicsBackend.ManifoldSeenForTests = m =>
            {
                if (m.Dynamic1 == m.Dynamic2)
                    return;
                bool corner = m.Points == 1;
                steps.AddOrUpdate(m.Step, corner, (_, was) => was || corner);
            };
            RunResult r;
            try
            {
                var o = new HarnessOptions { RateHz = 11.0, PhysicsRateHz = physicsRate, Hold = 3f, Duration = 8f, StartOffsetX = dx, StartOffsetY = dy };
                o.Jolt["VehicleBehaviour"] = behaviour;
                r = Harness.Harness.Run(Harness.Harness.Find("carturn"), o);
            }
            finally
            {
                JoltPhysicsBackend.ManifoldSeenForTests = null;
            }
            double roll = r.Samples.Max(s => Math.Abs(Math.Asin(Math.Clamp((Vector3.UnitY * s.Rotation).Z, -1f, 1f)) * 180.0 / Math.PI));
            _out.WriteLine($"share7 {behaviour} {physicsRate} {i} {dx:0.0000} {dy:0.0000} {steps.Values.Count(c => c)} {steps.Count} {roll:0.000}");
        }
    }
}
