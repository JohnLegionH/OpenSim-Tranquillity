/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

// Temporary measurement probe, never committed for NGC.
using System.Globalization;
using Xunit;
using Omv = OpenMetaverse;

namespace OpenSim.Region.PhysicsModules.Jolt.Tests;

public partial class PhysxSpikeTests
{
    private static void KfcWrite(string line)
    {
        string path = Environment.GetEnvironmentVariable("KFC_OUT");
        if (string.IsNullOrEmpty(path)) return;
        lock (typeof(PhysxSpikeTests)) File.AppendAllText(path, line + "\n");
    }

    [Theory]
    [MemberData(nameof(Cells))]
    public void Kfc_vehicle(double rate, int n)
    {
        int count = int.Parse(Environment.GetEnvironmentVariable("KFC_N") ?? "180", CultureInfo.InvariantCulture);
        var size = new Omv.Vector3(2f, 1f, 0.5f);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (bool edge in new[] { false, true })
            for (int i = 0; i < count; i++)
            {
                float k = (i - (count - 1) / 2f) * 1.0e-4f;
                var on = DriveOverGround(rate, n, true, edge, size, 15.0, k, null, true, true);
                int cuts = LastCuts;
                var off = DriveOverGround(rate, n, true, edge, size, 15.0, k, null, true, false);
                KfcWrite(string.Format(CultureInfo.InvariantCulture, "V|{0}|{1}|{2}|{3}|{4:0.000000}|{5:0.000}|{6:0.000}|{7:0.000}|{8:0.000}|{9}", rate, n, edge, i, k * 1000, on.MaxUp15, on.MaxDwy15, off.MaxUp15, off.MaxDwy15, cuts));
            }
        KfcWrite($"T|V|{rate}|{n}|{sw.Elapsed.TotalSeconds:0.0}");
    }

    [Theory]
    [MemberData(nameof(Cells))]
    public void Kfc_box(double rate, int n)
    {
        int count = int.Parse(Environment.GetEnvironmentVariable("KFC_NB") ?? "60", CultureInfo.InvariantCulture);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach ((string name, Omv.Vector3 size) in new[] { ("box", new Omv.Vector3(1f, 1f, 1f)), ("carbox", new Omv.Vector3(2f, 1f, 0.5f)) })
        {
            double bound = GroundUp15(5.0, 128, 40, 40 + 15 + 10);
            for (int i = 0; i < count; i++)
            {
                float k = (i - (count - 1) / 2f) * 1.0e-4f;
                var m = DriveOverGround(rate, n, true, true, size, 5.0, k, null);
                KfcWrite(string.Format(CultureInfo.InvariantCulture, "B|{0}|{1}|{2}|{3}|{4:0.000000}|{5:0.000}|{6:0.000}|{7:0.00}|{8:0.000}", rate, n, name, i, k * 1000, m.MaxUp15, bound, m.MaxTiltDegrees, m.MaxInjectionShare));
            }
        }
        KfcWrite($"T|B|{rate}|{n}|{sw.Elapsed.TotalSeconds:0.0}");
    }
}
