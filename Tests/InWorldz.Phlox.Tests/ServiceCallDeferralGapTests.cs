/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System.Reflection;
using Xunit;
using OpenMetaverse;
using OpenSim.Framework;
using OpenSim.Region.Framework.Interfaces;
using OpenSim.Services.Interfaces;
using OpenSim.Tests.Common;

namespace InWorldz.Phlox.Tests;

/// <summary>
/// Two calls that reach a service although the deferral advisor once said they did not: iwGetAgentData with
/// DATA_PAYINFO (the user account) and llRequestPermissions for an agent other than the owner (that agent's mute
/// list). Each is held at a gate the test controls, and another script keeps running meanwhile. A permission
/// request that ends while it is out (a reset, a removal, a newer request) sends no question.
/// </summary>
// Parallel: the fake services are registered on each test's own scene; no process-wide hook is touched.
public class ServiceCallDeferralGapTests
{
    private const int DATA_PAYINFO = 8, TRIGGER_ANIMATION = 0x10, ATTACH = 0x20;

    /// <summary>The account cache answering for the ids given to it, and for no other.</summary>
    private sealed class FakeCache : IUserAccountCacheModule
    {
        public readonly Dictionary<UUID, UserAccount> Known = new();
        public UserAccount Get(UUID id, out bool inCache) { inCache = Known.TryGetValue(id, out var a); return a; }
        public UserAccount Get(string name, out bool inCache) { inCache = false; return null; }
        public void Remove(string name) { }
        public void Remove(UUID id) => Known.Remove(id);
    }

    /// <summary>A mute list service that can hold an agent's lookup at a gate.</summary>
    private sealed class GatedMutes : IMuteListService
    {
        public readonly Dictionary<UUID, ServiceGate> Gates = new();
        public readonly Dictionary<UUID, UUID> Muted = new();
        public byte[] MuteListRequest(UUID agent, uint crc)
        {
            if (Gates.TryGetValue(agent, out var gate)) gate.Pass();
            return Muted.TryGetValue(agent, out var id)
                ? System.Text.Encoding.UTF8.GetBytes("1 " + id + " somebody|0\n")
                : Array.Empty<byte>();
        }
        public bool UpdateMute(MuteData mute) => false;
        public bool RemoveMute(UUID agentID, UUID muteID, string muteName) => false;
    }

    /// <summary>Puts <paramref name="cache"/> in place of the account cache the scene already has.</summary>
    private static void UseCache(SchedulerHarness h, IUserAccountCacheModule cache)
    {
        var current = h.Scene.RequestModuleInterface<IUserAccountCacheModule>();
        if (current != null) h.Scene.UnregisterModuleInterface(current);
        h.Scene.RegisterModuleInterface<IUserAccountCacheModule>(cache);
        Assert.Same(cache, h.Scene.RequestModuleInterface<IUserAccountCacheModule>());
    }

    private static SchedulerHarness Harness(int timeoutMs = 120000, bool chatThrottle = true)
        => new SchedulerHarness(cfg =>
        {
            cfg.Configs["InWorldz.Phlox"].Set("ServiceCallTimeoutMs", timeoutMs.ToString());
            if (!chatThrottle) cfg.Configs["InWorldz.Phlox"].Set("ChatThrottle", "false");
        });

    /// <summary>The owner's account is cached and there is a mute service, so only the mute list can need a lookup.</summary>
    private static GatedMutes Services(SchedulerHarness h)
    {
        var cache = new FakeCache();
        cache.Known[h.Prim.OwnerID] = null;
        UseCache(h, cache);
        var mutes = new GatedMutes();
        h.Scene.RegisterModuleInterface<IMuteListService>(mutes);
        return mutes;
    }

    private static TestClient Present(SchedulerHarness h)
        => (TestClient)SceneHelpers.AddScenePresence(h.Scene, UUID.Random()).ControllingClient;

    private static string Asker(UUID agent, int perms = TRIGGER_ANIMATION) =>
        "default { state_entry() { llSay(0, \"A asks\"); llRequestPermissions(\"" + agent + "\", " + perms + "); llSay(0, \"A after\"); }"
        + " run_time_permissions(integer p) { llSay(0, \"A rtp=\" + (string)p); } }";

    private static void Ticker(SchedulerHarness h)
    {
        h.RezScript(@"default { state_entry() { llSetTimerEvent(0.1); } timer() { llSay(0, ""B tick""); } }");
        Assert.True(h.PumpUntil(() => h.Said.Contains("B tick"), TestWait.Default), "B never ticked");
    }

    /// <summary>B ticks on while the gate holds A's call, and A has not gone on.</summary>
    private static void AssertOthersRun(SchedulerHarness h, ServiceGate gate)
    {
        Assert.True(h.PumpUntil(() => gate.Entered > 0, TestWait.Default), "the call never reached the service");
        int from = h.Said.Count;
        int Ticks() => h.Said.Skip(from).Count(m => m == "B tick");
        h.PumpUntil(() => Ticks() >= ServiceCallDeferralTests.TicksWhileWaiting || gate.Inside == 0, TimeSpan.FromSeconds(30));
        Assert.True(gate.Inside > 0, "the call left the gate before the test opened it");
        Assert.True(Ticks() >= ServiceCallDeferralTests.TicksWhileWaiting, $"B ticked only {Ticks()} times");
        Assert.DoesNotContain("A after", h.Said);
    }

    private static void WaitForTheLane(SchedulerHarness h, ServiceGate gate)
        => Assert.True(h.PumpUntil(() => gate.Inside == 0 && ServiceCallDeferralTests.IdleServiceThreads(h) > 0, TestWait.Default),
            "the call's thread never finished");

    [Fact]
    public void PayInfoLookupDoesNotStopOtherScripts()
    {
        using var h = Harness();
        using var gate = new ServiceGate();
        var id = UUID.Random();
        var account = UserAccountHelpers.CreateUserWithInventory(h.Scene, "Paying", "User", id, "pw");
        account.UserFlags = 3 << 2;   // payment information on file and used
        Assert.True(h.Scene.UserAccountService.StoreUserAccount(account));
        ServiceCallDeferralTests.InstallAccountGate(h, x => x == id ? gate : null);
        Ticker(h);

        h.RezScript("default { state_entry() { string s = iwGetAgentData(\"" + id + "\", " + DATA_PAYINFO + "); llSay(0, \"A after\"); llSay(0, \"pay=\" + s); } }");
        AssertOthersRun(h, gate);

        gate.Open();
        Assert.True(h.PumpUntil(() => h.Said.Any(m => m.StartsWith("pay=")), TestWait.Default), "A never answered");
        Assert.Contains("pay=3", h.Said);
    }

    [Fact]
    public void ACachedAccountAnswersPayInfoAtOnce()
    {
        using var h = Harness();
        var cache = new FakeCache();
        UseCache(h, cache);
        var item = h.RezScript("default { state_entry() { llSay(0, \"up\"); } }");
        Assert.True(h.PumpUntil(() => h.Said.Contains("up"), TestWait.Default), "the script never started");
        var id = UUID.Random();
        var args = new object[] { id.ToString(), DATA_PAYINFO };

        Assert.True(h.ApiFor(item).NeedsService("iwGetAgentData", args));
        cache.Known[id] = null;
        Assert.False(h.ApiFor(item).NeedsService("iwGetAgentData", args));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMuteListLookupDoesNotStopOtherScripts(bool muted)
    {
        using var h = Harness();
        using var gate = new ServiceGate();
        var mutes = Services(h);
        var client = Present(h);
        mutes.Gates[client.AgentId] = gate;
        if (muted) mutes.Muted[client.AgentId] = h.Prim.OwnerID;
        Ticker(h);

        h.RezScript(Asker(client.AgentId));
        AssertOthersRun(h, gate);
        Assert.Empty(client.ScriptQuestions);

        gate.Open();
        Assert.True(h.PumpUntil(() => h.Said.Contains("A after"), TestWait.Default), "A never went on");
        h.PumpFor(TimeSpan.FromMilliseconds(500));
        // Unmuted: the question, as before. Muted: no question and no run_time_permissions, as before.
        Assert.Equal(muted ? 0 : 1, client.ScriptQuestions.Count);
        Assert.DoesNotContain(h.Said, m => m.StartsWith("A rtp="));
    }

    [Fact]
    public void OnlyARequestThatReadsAMuteListWaitsForIt()
    {
        using var h = Harness();
        var cache = new FakeCache();
        cache.Known[h.Prim.OwnerID] = null;
        UseCache(h, cache);
        var other = Present(h);
        var item = h.RezScript("default { state_entry() { llSay(0, \"up\"); } }");
        Assert.True(h.PumpUntil(() => h.Said.Contains("up"), TestWait.Default), "the script never started");
        bool Waits(UUID agent, int perms) => h.ApiFor(item).NeedsService("llRequestPermissions", new object[] { agent.ToString(), perms });

        Assert.False(Waits(other.AgentId, TRIGGER_ANIMATION));   // no mute service: nothing to read
        h.Scene.RegisterModuleInterface<IMuteListService>(new GatedMutes());
        Assert.True(Waits(other.AgentId, TRIGGER_ANIMATION));
        Assert.False(Waits(h.Prim.OwnerID, TRIGGER_ANIMATION));  // the owner is never looked up
        Assert.False(Waits(UUID.Zero, TRIGGER_ANIMATION));       // a release
        Assert.False(Waits(other.AgentId, 0));                   // a release
        Assert.False(Waits(UUID.Random(), TRIGGER_ANIMATION));   // not in the region: refused before the read
        Assert.True(Waits(other.AgentId, ATTACH));
    }

    [Theory]
    [InlineData("mute list")]
    [InlineData("owner's account")]
    public void AResetWhileTheRequestIsOutSendsNoQuestion(string held)
    {
        using var h = Harness();
        using var gate = new ServiceGate();
        var client = Present(h);
        Hold(h, held, client.AgentId, gate);
        h.Prim.Description = client.AgentId.ToString();
        var item = h.RezScript(
            "default { state_entry() { key k = (key)llGetObjectDesc(); llSay(0, \"run \" + (string)k);"
            + " if (k) llRequestPermissions(k, " + TRIGGER_ANIMATION + "); } }");
        Assert.True(h.PumpUntil(() => gate.Inside > 0, TestWait.Default), "the request never reached the service");

        h.Prim.Description = "";   // the run after the reset asks for nothing
        h.Scene.EventManager.TriggerScriptReset(h.Prim.LocalId, item);
        Assert.True(h.PumpUntil(() => h.Said.Count(m => m.StartsWith("run ")) == 2, TestWait.Default), "the script was not reset");
        gate.Open();
        WaitForTheLane(h, gate);

        Assert.Empty(client.ScriptQuestions);
    }

    [Theory]
    [InlineData("mute list")]
    [InlineData("owner's account")]
    public void ARemovalWhileTheRequestIsOutSendsNoQuestion(string held)
    {
        using var h = Harness();
        using var gate = new ServiceGate();
        var client = Present(h);
        Hold(h, held, client.AgentId, gate);
        var item = h.RezScript(Asker(client.AgentId));
        Assert.True(h.PumpUntil(() => gate.Inside > 0, TestWait.Default), "the request never reached the service");

        h.Prim.Inventory.RemoveInventoryItem(item);
        h.PumpFor(TimeSpan.FromMilliseconds(500));
        gate.Open();
        WaitForTheLane(h, gate);

        Assert.Empty(client.ScriptQuestions);
    }

    /// <summary>Holds the request at the mute list, or at the owner's account lookup when that is not cached.</summary>
    private static void Hold(SchedulerHarness h, string held, UUID agent, ServiceGate gate)
    {
        if (held == "mute list") Services(h).Gates[agent] = gate;
        else ServiceCallDeferralTests.InstallAccountGate(h, x => x == h.Prim.OwnerID ? gate : null);
    }

    /// <summary>The deadline is read from the engine clock, which this class stops; the clock is process-wide.</summary>
    [Collection("phlox-state")]
    public class WithTheEngineClockStopped : IDisposable
    {
        private long m_now = 1_000_000;

        public WithTheEngineClockStopped()
            => InWorldz.Phlox.Util.Clock.SetSourceForTesting(() => (ulong)System.Threading.Interlocked.Read(ref m_now));

        public void Dispose() => InWorldz.Phlox.Util.Clock.SetSourceForTesting(null);

        /// <summary>
        /// The script asks, the call outlives its deadline, and the script asks another avatar. The first request,
        /// answered by the service after that, sends no question over the second.
        /// </summary>
        [Fact]
        public void ARequestThatOutlivedItsDeadlineSendsNoQuestionAfterANewerOne()
        {
            using var h = Harness(timeoutMs: 2000, chatThrottle: false);
            using var gate = new ServiceGate();
            var mutes = Services(h);
            var first = Present(h);
            var second = Present(h);
            mutes.Gates[first.AgentId] = gate;
            h.RezScript("default { state_entry() { llRequestPermissions(\"" + first.AgentId + "\", " + TRIGGER_ANIMATION + ");"
                + " llRequestPermissions(\"" + second.AgentId + "\", " + TRIGGER_ANIMATION + "); } }");
            Assert.True(h.PumpUntil(() => gate.Inside == 1, TestWait.Default), "the first request never reached the service");

            System.Threading.Interlocked.Add(ref m_now, 2001);
            Assert.True(h.PumpUntil(() => second.ScriptQuestions.Count == 1, TestWait.Default), "the second request sent no question");
            gate.Open();
            WaitForTheLane(h, gate);

            Assert.Empty(first.ScriptQuestions);
        }
    }
}
