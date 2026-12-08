/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using OpenMetaverse;
using SLua.ScriptEngine.Bindings;
using Xunit;

namespace SLua.ScriptEngine.Tests;

/// <summary>
/// A script that fails over and over writes one full Error entry per 60 seconds, not one per failure; the failures in between are
/// counted and the next entry says how many were left out.
/// </summary>
[Collection("native-library")]
public class FailureLogTests
{
    [Fact]
    public void RepeatedFailuresOfOneScriptWriteOneEntryInTheWindow()
    {
        var log = new RecordingLog();
        double now = 100;
        var failures = new FailureLog(log, () => now);

        for (int i = 0; i < 5; i++)
        {
            failures.Error("script 1", "boom " + i);
            now += 5;
        }

        Assert.Single(log.Errors);
        Assert.Contains("boom 0", log.Errors.Single());
    }

    [Fact]
    public void TheNextEntryAfterTheWindowCountsTheFailuresLeftOut()
    {
        var log = new RecordingLog();
        double now = 100;
        var failures = new FailureLog(log, () => now);
        failures.Error("script 1", "first");
        for (int i = 0; i < 4; i++) { now += 10; failures.Error("script 1", "again"); }
        Assert.Single(log.Errors);

        now = 100 + 60;
        failures.Error("script 1", "later");

        string[] errors = log.Errors.ToArray();
        Assert.Equal(2, errors.Length);
        Assert.Contains("later", errors[1]);
        Assert.Contains("4 further failures", errors[1]);
    }

    [Fact]
    public void AnEntryWithNothingLeftOutCarriesNoCount()
    {
        var log = new RecordingLog();
        double now = 0;
        var failures = new FailureLog(log, () => now);
        failures.Error("script 1", "first");
        now = 61;
        failures.Error("script 1", "second");

        Assert.DoesNotContain("further", log.Errors.Last());
    }

    [Fact]
    public void EachScriptHasItsOwnWindow()
    {
        var log = new RecordingLog();
        var failures = new FailureLog(log, () => 5);

        failures.Error("script 1", "one");
        failures.Error("script 2", "two");
        failures.Error("script 1", "one again");

        Assert.Equal(2, log.Errors.Count());
    }

    [Fact]
    public void ACompilerCrashOnTheSameScriptIsLoggedOncePerWindow()
    {
        var log = new RecordingLog();
        double now = 0;
        using var compiler = new ScriptCompiler(null, (text, lsl) => throw new InvalidOperationException("native failure"), log, null, () => now);

        for (int i = 0; i < 4; i++)
            compiler.Compile("--!slua\nlocal x = 1\n");

        Assert.Single(log.Errors);
        now = 61;
        compiler.Compile("--!slua\nlocal x = 1\n");
        Assert.Equal(2, log.Errors.Count());
        Assert.Contains("3 further failures", log.Errors.Last());
    }

    [RequiresNativeFact]
    public void AScriptWhoseHostFunctionFailsOnEveryCallLogsItOnce()
    {
        using var rig = new EngineRig(tweak: o =>
        {
            Func<Vm> previous = o.VmFactory;
            o.VmFactory = () =>
            {
                Vm vm = previous();
                vm.Register("ossl", "Boom", (tag, a) => throw new InvalidOperationException("injected"));
                return vm;
            };
        });
        UUID item = rig.Rez(EngineRig.Slua("for i = 1, 6 do pcall(ossl.Boom) end\nossl.Mark('done')\n"));
        Assert.True(SchedulerHarness.WaitFor(() => rig.MarksOf(item).Contains("done")));

        Assert.Single(rig.Log.Errors, l => l.Contains("ossl.Boom"));
    }
}
