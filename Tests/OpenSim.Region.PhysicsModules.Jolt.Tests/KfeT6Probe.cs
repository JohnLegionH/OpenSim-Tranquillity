/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

// TEMPORARY DIAGNOSTIC: per-step trace of the T6 rest cells, and a check of gravity given through a force
// against the same gravity given through the gravity factor. Not part of any change.
using System.Numerics;
using Xunit;
using Omv = OpenMetaverse;

namespace OpenSim.Region.PhysicsModules.Jolt.Tests;

public partial class PhysxSpikeTests
{
    private static readonly string KfeOut = Environment.GetEnvironmentVariable("KFE_OUT") ?? "kfe-t6.txt";
    private static void KfeW(string s) { lock (KfeOut) System.IO.File.AppendAllText(KfeOut, s + "\n"); }

    [Theory]
    [InlineData(64.0, 3)]
    [InlineData(64.0, 4)]
    [InlineData(45.0, 1)]
    public void Kfe_t6_trace(double rate, int n)
    {
        foreach ((string label, float gm, float buoy) in new[] { ("control", 1f, 0f), ("multiplier 28", 28f, 0f), ("buoyancy -2", 1f, -2f) })
        {
            using var p = new SpikeProbe(rate, n, null, null, null);
            JoltPrim box = p.Box(new Omv.Vector3(1f, 1f, 1f), new Omv.Vector3(128f, 128f, 25.6f));
            box.GravModifier = gm;
            box.Buoyancy = buoy;
            StepTrace trace = p.Trace(box);
            p.RunTo(5.0);
            double settle = trace.Rows.Where(r => r.T >= 0.3).Select(r => (double)Math.Abs(r.V.Z)).DefaultIfEmpty(0).Max();
            double late = trace.Rows.Where(r => r.T >= 1.5).Select(r => (double)Math.Abs(r.V.Z)).DefaultIfEmpty(0).Max();
            double lastMoving = trace.Rows.Where(r => Math.Abs(r.V.Z) >= 0.05f).Select(r => r.T).DefaultIfEmpty(0).Max();
            KfeW(FormattableString.Invariant($"T6SUM rate={rate} n={n} {label}: restitution={box.Restitution:0.000} friction={box.Friction:0.000} max|vz|>=0.3s={settle:0.000} max|vz|>=1.5s={late:0.000} last|vz|>=0.05 at t={lastMoving:0.0000} rows={trace.Rows.Count}"));
            foreach (StepRow r in trace.Rows.Where(r => r.T <= 1.6))
                KfeW(FormattableString.Invariant($"T6ROW rate={rate} n={n} {label} t={r.T:0.00000} z={r.P.Z:0.00000} vz={r.V.Z:0.00000} vx={r.V.X:0.0000} vy={r.V.Y:0.0000} wx={r.W.X:0.0000} wy={r.W.Y:0.0000}"));
        }
    }

    // The same weight given two ways: gravity factor 28, or gravity factor 1 plus a constant downward force of 27 m g
    // (applied each step through the body's force). Started touching the top of a static box, and dropped 0.5 m onto it.
    [Theory]
    [InlineData(64.0, 3)]
    [InlineData(45.0, 1)]
    public void Kfe_force_gravity(double rate, int n)
    {
        foreach (float restitution in new[] { 0f, 0.5f })
        foreach (float gap in new[] { 0f, 0.5f })
        foreach (string how in new[] { "factor", "force" })
        {
            using var p = new SpikeProbe(rate, n, null, null, null);
            p.Static(new Omv.Vector3(4f, 4f, 2f), new Omv.Vector3(128f, 128f, 30f));   // top at 31
            JoltPrim box = p.Box(new Omv.Vector3(1f, 1f, 1f), new Omv.Vector3(128f, 128f, 31.5f + gap));
            box.Restitution = restitution;
            if (how == "factor") box.GravModifier = 28f;
            StepTrace trace = p.Trace(box);
            if (how == "force") box.Force = new Omv.Vector3(0f, 0f, -27f * box.Mass * G);
            p.RunTo(3.0);
            double up = trace.Rows.Select(r => (double)r.V.Z).DefaultIfEmpty(0).Max();
            double settle = trace.Rows.Where(r => r.T >= 0.3).Select(r => (double)Math.Abs(r.V.Z)).DefaultIfEmpty(0).Max();
            double topZ = trace.Rows.Where(r => r.T >= 0.05).Select(r => (double)r.P.Z).DefaultIfEmpty(0).Max();
            double endZ = trace.Rows.Count > 0 ? trace.Rows[^1].P.Z : 0;
            KfeW(FormattableString.Invariant($"FG rate={rate} n={n} restitution={restitution} gap={gap} {how}: max up vz={up:0.0000} max|vz|>=0.3s={settle:0.0000} max z after 0.05s={topZ:0.00000} end z={endZ:0.00000}"));
        }
    }
}
