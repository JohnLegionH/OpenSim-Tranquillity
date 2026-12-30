/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System.Diagnostics;
using Xunit;

namespace SLua.ScriptEngine.Tests;

/// <summary>
/// The thread's processor clock the overrun rule reads. Where it cannot be read the engine falls back to the older rule
/// without a word, so this test is what notices that on a system the engine supports.
/// </summary>
public class ThreadCpuClockTests
{
    [Fact]
    public void TheThreadsProcessorClockGivesARealValueAndMovesWithWork()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() || OperatingSystem.IsLinux(), "no processor clock is read on this system");
        double start = ThreadCpuClock.Seconds();
        Assert.False(double.IsNaN(start), "the thread's processor time cannot be read, so overruns are judged by the older rule");

        // A thread that sleeps uses next to none: this is processor time, not wall time.
        Thread.Sleep(300);
        double slept = ThreadCpuClock.Seconds();
        Assert.InRange(slept - start, 0.0, 0.15);

        // Work moves it. The cap is wall time, generous for a busy machine.
        var cap = Stopwatch.StartNew();
        double sum = 0;
        while (ThreadCpuClock.Seconds() - slept < 0.05 && cap.Elapsed.TotalSeconds < 30)
            sum += Math.Sqrt(sum + 1);
        Assert.True(ThreadCpuClock.Seconds() - slept >= 0.05, "the processor time did not move with work (" + sum + ")");
    }
}
