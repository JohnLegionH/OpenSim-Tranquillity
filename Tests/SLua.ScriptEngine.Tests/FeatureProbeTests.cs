/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using OpenMetaverse;
using Xunit;

namespace SLua.ScriptEngine.Tests;

/// <summary>
/// The single-feature probes: 79 small SLua scripts, each using one feature of Second Life's SLua (syntax, the standard
/// library, metamethods, the vector and quaternion types, LLEvents, LLTimers, table keys) and asserting what Second Life's
/// documentation says it does. A probe passes when its script runs to the end with no fault and no reported error, so a
/// failed assert is a failed probe. The probes are in TestData/feature-probes.txt, one section per probe under a line
/// "=== name".
/// </summary>
[Collection("native-library")]
public class FeatureProbeTests
{
    private static readonly string ProbeFile = Path.Combine(AppContext.BaseDirectory, "TestData", "feature-probes.txt");

    /// <summary>Text spliced in front of every probe by the test that proves the check can fail; empty in a normal run.</summary>
    private static readonly string Prelude = Environment.GetEnvironmentVariable("SLUA_PROBE_PRELUDE") ?? "";

    /// <summary>
    /// Probes of Luau's 64-bit integer type and its integer library, which Luau withdrew in release 747
    /// (luau-lang/rfcs#269). A script using either is refused; see the test of that.
    /// </summary>
    private static readonly string[] Refused = { "49_integer_type", "75_integer_literal" };

    public static IEnumerable<object[]> Probes() => Read().Keys.Where(k => !Refused.Contains(k)).Select(k => new object[] { k });

    private static Dictionary<string, string> Read()
    {
        var probes = new Dictionary<string, string>();
        string name = null;
        var body = new List<string>();
        void Flush()
        {
            if (name != null) probes[name] = string.Join("\n", body);
        }
        foreach (string line in File.ReadAllLines(ProbeFile))
        {
            if (line.StartsWith("=== "))
            {
                Flush();
                name = line.Substring(4).Trim();
                body.Clear();
            }
            else body.Add(line);
        }
        Flush();
        return probes;
    }

    [Fact]
    public void TheProbeFileHoldsSeventyNineProbes()
    {
        Dictionary<string, string> probes = Read();
        Assert.Equal(79, probes.Count);
        Assert.All(probes, p => Assert.False(string.IsNullOrWhiteSpace(p.Value), p.Key + " is empty"));
    }

    private static void RunToTheEnd(string label, string source)
    {
        using var rig = new BindingRig();
        SchedulerScript s = rig.H.AddAndStart(Prelude + source, lsl: false);
        // Timers and event registration are given a few seconds of script time to fire.
        for (int i = 0; i < 6; i++)
        {
            rig.H.Pump();
            rig.H.Advance(1.1);
        }
        Assert.True(rig.H.FaultedScripts.IsEmpty, label + " faulted: " + string.Join(" / ", rig.H.FaultedScripts.Select(f => f.FaultMessage)));
        Assert.True(rig.H.ReportedErrors.IsEmpty, label + " reported: " + string.Join(" / ", rig.H.ReportedErrors));
        Assert.NotEqual(ScriptRunState.Loading, s.State);
    }

    [RequiresNativeTheory]
    [MemberData(nameof(Probes))]
    public void AProbeRunsToTheEndWithNoFaultAndNoError(string probe) => RunToTheEnd(probe, Read()[probe]);

    [RequiresNativeTheory]
    [InlineData("49_integer_type", "attempt to index nil with 'create'")]
    [InlineData("75_integer_literal", "Malformed number")]
    public void AScriptUsingTheWithdrawnIntegerTypeIsRefusedWithAClearErrorAndHarmsNothingElse(string probe, string error)
    {
        using var rig = new EngineRig();
        UUID running = rig.Rez(EngineRig.Lsl(EngineRig.Probe));
        rig.WaitScheduled(running);
        rig.PostProbe(running, 1);
        Assert.True(rig.Heard(running, 1), "the script rezzed first did not run");

        rig.Rez(EngineRig.Slua(Read()[probe]));
        string[] Told() => rig.Messages.Failures.SelectMany(f => f.Errors).Concat(rig.Messages.Shouts.Select(s => s.Text)).ToArray();
        Assert.True(SchedulerHarness.WaitFor(() => Told().Any(t => t.Contains(error))),
            "the owner was not told '" + error + "': " + string.Join(" / ", Told()));

        rig.PostProbe(running, 2);
        Assert.True(rig.Heard(running, 2), "the script that was running stopped answering");
        UUID after = rig.Rez(EngineRig.Lsl(EngineRig.Probe));
        rig.WaitScheduled(after);
        rig.PostProbe(after, 3);
        Assert.True(rig.Heard(after, 3), "a script rezzed afterwards did not run");
    }

    /// <summary>
    /// What tostring prints for a number that is not exact. Linden Lab's runtime prints the shortest text that reads back as
    /// the same double (VM/src/lnumprint.cpp, the Schubfach method; its own test tests/conformance/strconv.luau expects
    /// tostring(math.pi) to be "3.141592653589793"), so one third has sixteen digits. Lua 5.1's "%.14g" would give fourteen
    /// ("0.33333333333333"), and the number is a double, not a 32-bit float.
    /// </summary>
    [RequiresNativeFact]
    public void TostringOfAnInexactNumberIsTheShortestTextThatReadsBack()
    {
        RunToTheEnd("tostring",
            "assert(tostring(1 / 3) == \"0.3333333333333333\")\n" +
            "assert(tostring(100 / 3) == \"33.333333333333336\")\n" +
            "assert(tostring(math.pi) == \"3.141592653589793\")\n" +
            "assert(tostring(0.1) == \"0.1\")\n" +
            "assert(tostring(100000000000000) == \"100000000000000\")");
    }
}
