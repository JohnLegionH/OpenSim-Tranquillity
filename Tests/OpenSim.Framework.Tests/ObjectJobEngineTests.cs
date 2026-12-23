/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System.Collections.Concurrent;
using System.Reflection;
using Xunit;

namespace OpenSim.Framework.Tests;

/// <summary>
/// ObjectJobEngine runs queued jobs on at most its concurrency limit of threads. Each job here is an Action.
/// </summary>
public class ObjectJobEngineTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    [Fact]
    public void Enqueue_WhileTheOnlyWorkerIsBusyAndBelowTheLimit_RunsTheSecondJob()
    {
        using ManualResetEventSlim started = new();
        using ManualResetEventSlim release = new();
        using ManualResetEventSlim second = new();
        using ObjectJobEngine engine = Engine(3);

        engine.Enqueue((Action)(() => { started.Set(); release.Wait(Wait); }));
        Assert.True(started.Wait(Wait, TestContext.Current.CancellationToken));
        engine.Enqueue((Action)(() => second.Set()));
        bool ran = second.Wait(Wait, TestContext.Current.CancellationToken);
        release.Set();

        Assert.True(ran, "the second job waited behind the busy worker");
    }

    [Fact]
    public void Enqueue_WithALimitOfOne_RunsTheJobsInOrderOneAtATime()
    {
        ConcurrentQueue<int> order = new();
        using CountdownEvent done = new(50);
        using ObjectJobEngine engine = Engine(1);
        int running = 0, most = 0;

        for (int i = 0; i < 50; i++)
        {
            int job = i;
            engine.Enqueue((Action)(() =>
            {
                most = Math.Max(most, Interlocked.Increment(ref running));
                order.Enqueue(job);
                Interlocked.Decrement(ref running);
                done.Signal();
            }));
        }

        Assert.True(done.Wait(Wait, TestContext.Current.CancellationToken));
        Assert.Equal(Enumerable.Range(0, 50), order);
        Assert.Equal(1, most);
    }

    [Fact]
    public void Enqueue_UnderAFlood_NeverRunsMoreJobsThanTheLimit()
    {
        const int Limit = 3;
        using CountdownEvent done = new(200);
        using CountdownEvent full = new(Limit);
        using ManualResetEventSlim release = new();
        using ObjectJobEngine engine = Engine(Limit);
        int running = 0, most = 0, filled = 0;

        Parallel.For(0, 200, _ => engine.Enqueue((Action)(() =>
        {
            int now = Interlocked.Increment(ref running);
            int seen;
            while (now > (seen = Volatile.Read(ref most)) && Interlocked.CompareExchange(ref most, now, seen) != seen) { }
            if (Interlocked.Increment(ref filled) <= Limit)
                full.Signal();
            release.Wait(Wait);
            Interlocked.Decrement(ref running);
            done.Signal();
        })));
        bool allThreadsBusy = full.Wait(Wait, TestContext.Current.CancellationToken);
        release.Set();

        Assert.True(allThreadsBusy, "fewer jobs than the limit ran together");
        Assert.True(done.Wait(Wait, TestContext.Current.CancellationToken));
        Assert.Equal(Limit, most);
    }

    [Fact]
    public void IdleThreads_AfterTheHoldTime_End()
    {
        using ObjectJobEngine engine = Engine(3);

        RunThreeTogether(engine);

        Assert.True(SpinWait.SpinUntil(() => Threads(engine) == 0, Wait), "idle threads did not end");
    }

    [Fact]
    public void Dispose_WithIdleThreads_StopsThemAll()
    {
        // A hold time far beyond the wait, so only Dispose can end the threads.
        ObjectJobEngine engine = Engine(3, 600_000);
        RunThreeTogether(engine);

        engine.Dispose();

        Assert.True(SpinWait.SpinUntil(() => Threads(engine) == 0, Wait), "threads outlived Dispose");
    }

    private static void RunThreeTogether(ObjectJobEngine engine)
    {
        using Barrier together = new(4);
        for (int i = 0; i < 3; i++)
            engine.Enqueue((Action)(() => together.SignalAndWait(Wait)));
        Assert.True(together.SignalAndWait(Wait), "the three jobs did not run together");
    }

    private static int Threads(ObjectJobEngine engine) =>
        (int)typeof(ObjectJobEngine).GetField("m_numberThreads", BindingFlags.Instance | BindingFlags.NonPublic)
            .GetValue(engine);

    private static ObjectJobEngine Engine(int limit, int holdMs = 200) =>
        new(o => ((Action)o)(), "ObjectJobEngineTest", holdMs, limit);
}
