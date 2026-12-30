/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System;
using System.Linq;
using System.Threading;
using Xunit;

namespace SLua.ScriptEngine.Tests;

/// <summary>How a worker copes with failures: isolated failures do not add up, a failing turn does not strand its script, and a worker that is gone or slow to stop does not hold the region up.</summary>
[Collection("native-library")]
public class SchedulerWorkerRobustnessTests
{
    private const string Yielder = "while true do ossl.Count() coroutine.yield() end";

    [RequiresNativeFact]
    public void FailuresSeparatedBySuccessfulPassesDoNotStopTheWorker()
    {
        int calls = 0;
        using var h = new SchedulerHarness(threads: true, clock: new MonotonicClock(), configure: o =>
        {
            o.MaxWorkerCrashes = 3;
            o.WorkerRestartDelayMs = 1;
            // Two failed passes, then a good one, again and again: never three in a row, eight in all.
            o.BeforePass = (worker, pass) => { int n = Interlocked.Increment(ref calls); if (n <= 12 && n % 3 != 0) throw new InvalidOperationException("injected"); };
        });
        SchedulerScript s = h.Add(Yielder);
        h.Scheduler.Start(s);

        Assert.True(SchedulerHarness.WaitFor(() => Volatile.Read(ref calls) > 13));
        long count = h.CountOf(s);
        Assert.True(SchedulerHarness.WaitFor(() => h.CountOf(s) > count + 10)); // still running
        Assert.Equal(0, h.Scheduler.GetStats().FailedWorkers);
        Assert.Empty(h.StoppedWorkers);
        Assert.Equal(8, h.Scheduler.GetStats().Crashes);
    }

    [RequiresNativeFact]
    public void AScriptWhoseTurnFailsIsFaultedNotStrandedAndTheWorkerCarriesOn()
    {
        int armed = 0;
        SchedulerScript bad = null;
        using var h = new SchedulerHarness(threads: true, clock: new MonotonicClock(), configure: o =>
        {
            o.WorkerRestartDelayMs = 1;
            o.BeforeTurn = s => { if (bad != null && ReferenceEquals(s, Volatile.Read(ref bad)) && Volatile.Read(ref armed) != 0) throw new InvalidOperationException("injected turn failure"); };
        });
        bad = h.Add(Yielder);
        SchedulerScript good = h.Add(Yielder);
        h.Scheduler.Start(bad);
        h.Scheduler.Start(good);
        Assert.True(SchedulerHarness.WaitFor(() => h.CountOf(bad) > 0 && h.CountOf(good) > 0));
        Volatile.Write(ref armed, 1);

        Assert.True(SchedulerHarness.WaitFor(() => h.FaultedScripts.Contains(bad)));
        Assert.True(SchedulerHarness.WaitFor(() => bad.State == ScriptRunState.Faulted));
        long count = h.CountOf(good);
        Assert.True(SchedulerHarness.WaitFor(() => h.CountOf(good) > count + 10));
        Assert.Equal(0, h.Scheduler.GetStats().Crashes);
        Assert.Contains(h.Log.Errors, e => e.Contains("injected turn failure"));
    }

    [RequiresNativeFact]
    public void AskingAFailedWorkerForStateToCarryDoesNotWaitOutTheTimeout()
    {
        int armed = 0;
        using var h = new SchedulerHarness(threads: true, clock: new MonotonicClock(), configure: o =>
        {
            o.MaxWorkerCrashes = 2;
            o.WorkerRestartDelayMs = 1;
            o.BeforePass = (worker, pass) => { if (Volatile.Read(ref armed) != 0) throw new InvalidOperationException("injected"); };
        });
        SchedulerScript s = h.Add(Yielder);
        h.Scheduler.Start(s);
        Assert.True(SchedulerHarness.WaitFor(() => h.CountOf(s) > 0));
        Volatile.Write(ref armed, 1);
        Assert.True(SchedulerHarness.WaitFor(() => !h.StoppedWorkers.IsEmpty));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var records = h.Scheduler.CaptureForCarry(new[] { s }, 20000, out bool timedOut);

        Assert.True(watch.ElapsedMilliseconds < 5000, $"the capture waited {watch.ElapsedMilliseconds} ms");
        Assert.False(timedOut);
        Assert.Empty(records);
    }

    [RequiresNativeFact]
    public void AWorkerThatMissesItsStopSaysItsFinalSaveMayNotBeWritten()
    {
        var h = new SchedulerHarness(threads: true, clock: new MonotonicClock(), configure: o => o.StopWaitMs = 100);
        SchedulerScript s = h.Add("ossl.Mark('in', 'x') ossl.Hold()");
        h.Scheduler.Start(s);
        Assert.True(SchedulerHarness.WaitFor(() => h.Marks.Any(m => m.Contains(":in:")))); // from here the script is inside its host call and the worker cannot be reached

        try
        {
            h.Dispose();

            Assert.Contains(h.Log.Errors, e => e.Contains("did not stop") && e.Contains("may not be saved"));
            Assert.Equal(1, h.Scheduler.StragglerWorkers);
        }
        finally
        {
            h.Release.Set(); // the worker leaves its host call and ends
        }
    }
}
