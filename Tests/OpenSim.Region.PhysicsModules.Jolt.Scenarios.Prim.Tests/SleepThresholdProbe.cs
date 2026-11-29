// Diagnostic probe, never committed to a PR branch: sweeps physics rate x sleep threshold for two resting stacks.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using OpenMetaverse;
using OpenSim.Region.PhysicsModules.Jolt.Harness;
using Xunit;

namespace OpenSim.Region.PhysicsModules.Jolt.Tests;

[Collection(JoltNativeSerial.Name)]
public class SleepThresholdProbe
{
    private readonly ITestOutputHelper _out;
    public SleepThresholdProbe(ITestOutputHelper output) => _out = output;

    private static readonly Vector3 B = new(0.5f, 0.5f, 0.5f);

    private static readonly HashSet<HarnessPart> Woke = new();
    private static void Watch(Run r)
    {
        foreach (HarnessPart p in r.Parts)
        {
            if (!p.Physical || p.Actor is not JoltPrim jp)
                continue;
            p.SleepWatched = true;
            p.Trace?.Add((r.Now, p.Actor.Position, p.Actor.Velocity));
            if (jp.BodyAwake)
                Woke.Add(p);
            p.AsleepAtEnd = jp.PhysicalAndAsleep;
            if (p.AsleepAtEnd && Woke.Contains(p) && double.IsNaN(p.SleptAt))
                p.SleptAt = r.Now;
        }
    }

    private static HarnessPart Box(Run r, string name, Vector3 at)
    {
        HarnessPart p = PhantomScenarios.AddPart(r, name, B, at, true, false, false, false);
        p.Actor.Friction = 0.6f;
        p.Actor.Restitution = 0.5f;
        p.Trace = new List<(double, Vector3, Vector3)>();
        return p;
    }

    private static Scenario Tower => new()
    {
        Name = "probe-tower-10",
        Description = "ten boxes",
        DefaultDuration = _ => 6f,
        Setup = r =>
        {
            float g = r.GroundAt(128f, 128f);
            HarnessPart top = null;
            for (int i = 0; i < 10; i++)
                top = Box(r, $"box{i + 1}", new Vector3(128f, 128f, g + B.Z * (i + 0.5f)));
            r.Actor = top.Actor;
            r.ActorSize = B;
        },
        Input = Watch,
    };

    // Six boxes in a pyramid of 3, 2, 1: each upper box rests across two below it.
    private static Scenario Pyramid => new()
    {
        Name = "probe-pyramid-6",
        Description = "pyramid",
        DefaultDuration = _ => 6f,
        Setup = r =>
        {
            float g = r.GroundAt(128f, 128f);
            HarnessPart top = null;
            int n = 0;
            for (int row = 0; row < 3; row++)
                for (int i = 0; i < 3 - row; i++)
                    top = Box(r, $"p{++n}", new Vector3(128f + (i - (2 - row) * 0.5f) * 0.52f, 128f, g + B.Z * (row + 0.5f)));
            r.Actor = top.Actor;
            r.ActorSize = B;
        },
        Input = Watch,
    };

    [Fact]
    public void Sweep()
    {
        var rates = new[] { 0.0, 11.0, 22.5, 30.0, 45.0, 60.0, 90.0 };
        string th = Environment.GetEnvironmentVariable("KFD2_THRESHOLDS") ?? "default,0.03,0.035,0.04,0.045,0.05,0.06";
        string outFile = Environment.GetEnvironmentVariable("KFD2_OUT");
        var lines = new List<string> { "scene\trate\tthreshold\tsleptAtMax\tallAsleepEnd\ttopMoved_mm\tmaxMoved_mm\ttopSpeedMax_2to4s" };
        foreach (Scenario sc in new[] { Tower, Pyramid })
            foreach (double rate in rates)
                foreach (string t in th.Split(','))
                {
                    var o = new HarnessOptions { RateHz = 11.0, PhysicsRateHz = rate };
                    if (t != "default")
                        o.Jolt["SleepVelocityThreshold"] = t;
                    RunResult r = Harness.Harness.Run(sc, o);
                    var parts = r.Parts.Where(p => p.Physical).ToList();
                    double slept = parts.Any(p => double.IsNaN(p.SleptAt)) ? double.NaN : parts.Max(p => p.SleptAt);
                    bool all = parts.All(p => p.AsleepAtEnd);
                    HarnessPart top = parts[^1];
                    float topMoved = Vector3.Distance(top.Position, top.EndPosition) * 1000f;
                    float maxMoved = parts.Max(p => Vector3.Distance(p.Position, p.EndPosition)) * 1000f;
                    float topSpeed = top.Trace.Where(s => s.T >= 2 && s.T <= 4).Select(s => s.Velocity.Length()).DefaultIfEmpty(0f).Max();
                    lines.Add(string.Join("\t", sc.Name, rate.ToString(CultureInfo.InvariantCulture), t,
                        slept.ToString("0.000", CultureInfo.InvariantCulture), all, topMoved.ToString("0.0", CultureInfo.InvariantCulture),
                        maxMoved.ToString("0.0", CultureInfo.InvariantCulture), topSpeed.ToString("0.0000", CultureInfo.InvariantCulture)));
                }
        foreach (string l in lines)
            _out.WriteLine("KFD2 " + l);
        if (!string.IsNullOrEmpty(outFile))
            File.WriteAllLines(outFile, lines);
    }
}
