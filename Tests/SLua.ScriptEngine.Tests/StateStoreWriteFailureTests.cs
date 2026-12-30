/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Linq;
using Nini.Config;
using OpenMetaverse;
using Xunit;

namespace SLua.ScriptEngine.Tests;

/// <summary>A failed write of a script's state is tried again a bounded number of times, then reported once; set-aside rows are pruned by age.</summary>
public class StateStoreWriteFailureTests
{
    /// <summary>A generous cap: on a machine busy with other work one commit to disk has taken over ten seconds.</summary>
    private const int FlushCapMs = 60_000;

    private sealed class Clock
    {
        public DateTimeOffset Now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static SqliteStateStore NewStore(TempFolder dir, RecordingLog log, StateStoreOptions options) =>
        new SqliteStateStore(System.IO.Path.Combine(dir.Path, "state.db"), "SLua", log, 5000, options);

    private static void Busy() => throw new SQLiteException(SQLiteErrorCode.Busy, "database is locked (test)");

    [Fact]
    public void AWriteThatFailsTwiceIsWrittenOnTheThirdTryWithTheWaitsDoubling()
    {
        using var dir = new TempFolder();
        var log = new RecordingLog();
        var waits = new List<int>();
        using SqliteStateStore store = NewStore(dir, log, new StateStoreOptions { WriteRetries = 3, WriteRetryDelayMs = 100, Wait = waits.Add });
        UUID item = UUID.Random(), asset = UUID.Random();
        store.FailWriteFor = (id, attempt) => id == item && attempt <= 2;

        store.Save(item, asset, new byte[] { 7 });

        Assert.True(store.Flush(FlushCapMs));
        Assert.Equal(new byte[] { 7 }, store.Load(item, asset));
        Assert.Equal(new[] { 100, 200 }, waits);
        Assert.Empty(log.Warnings);
        Assert.Empty(log.Errors);
    }

    [Fact]
    public void AWriteThatKeepsFailingIsGivenUpAfterTheRetriesAndLoggedOnceAsAWarning()
    {
        using var dir = new TempFolder();
        var log = new RecordingLog();
        var waits = new List<int>();
        int attempts = 0;
        using SqliteStateStore store = NewStore(dir, log, new StateStoreOptions { WriteRetries = 2, WriteRetryDelayMs = 10, Wait = waits.Add });
        UUID item = UUID.Random(), asset = UUID.Random();
        store.FailWriteFor = (id, attempt) => { if (id == item) attempts++; return id == item; };

        store.Save(item, asset, new byte[] { 1 });

        Assert.True(store.Flush(FlushCapMs));
        Assert.Equal(3, attempts);          // the first try and two retries
        Assert.Equal(new[] { 10, 20 }, waits);
        Assert.Single(log.Warnings);
        Assert.Empty(log.Errors);
        Assert.Contains(item.ToString(), log.Warnings.Single());
    }

    [Fact]
    public void AStoreThatKeepsFailingWarnsOncePerRunOfFailuresNotOncePerScript()
    {
        using var dir = new TempFolder();
        var log = new RecordingLog();
        using SqliteStateStore store = NewStore(dir, log, new StateStoreOptions { WriteRetries = 0, Wait = _ => { } });
        bool failing = true;
        store.FailWriteFor = (_, _) => failing;
        for (int i = 0; i < 5; i++)
            store.Save(UUID.Random(), UUID.Random(), new byte[] { 1 });
        Assert.True(store.Flush(FlushCapMs));
        Assert.Single(log.Warnings);

        failing = false;
        UUID ok = UUID.Random();
        store.Save(ok, UUID.Zero, new byte[] { 2 });
        Assert.True(store.Flush(FlushCapMs));
        failing = true;
        store.Save(UUID.Random(), UUID.Random(), new byte[] { 3 });
        Assert.True(store.Flush(FlushCapMs));

        Assert.Equal(2, log.Warnings.Count()); // a second run of failures, after a write that worked
    }

    [Fact]
    public void ASetAsideRowOlderThanTheKeepTimeIsPrunedWithTheNextWrite()
    {
        using var dir = new TempFolder();
        var clock = new Clock();
        using SqliteStateStore store = NewStore(dir, new RecordingLog(), new StateStoreOptions { SetAsideKeepDays = 30, Clock = () => clock.Now });
        UUID old = UUID.Random(), young = UUID.Random(), asset = UUID.Random();
        store.Save(old, asset, new byte[] { 1 });
        store.Reject(old, "old");
        Assert.True(store.Flush(FlushCapMs));
        clock.Now = clock.Now.AddDays(20);
        store.Save(young, asset, new byte[] { 2 });
        store.Reject(young, "young");
        Assert.True(store.Flush(FlushCapMs));
        Assert.NotNull(store.RejectedReason(old));

        clock.Now = clock.Now.AddDays(15);   // old is 35 days, young 15
        store.Save(UUID.Random(), asset, new byte[] { 3 });
        Assert.True(store.Flush(FlushCapMs));

        Assert.Null(store.RejectedReason(old));
        Assert.Equal("young", store.RejectedReason(young));
    }

    [Fact]
    public void ARetriedMarkIsPrunedWithItsSetAsideRow()
    {
        using var dir = new TempFolder();
        var clock = new Clock();
        using SqliteStateStore store = NewStore(dir, new RecordingLog(), new StateStoreOptions { SetAsideKeepDays = 1, Clock = () => clock.Now });
        UUID item = UUID.Random(), asset = UUID.Random();
        store.Save(item, asset, new byte[] { 1 });
        store.Reject(item, "bad");
        Assert.True(store.Flush(FlushCapMs));
        long id = store.PendingRejected(item)!.Value.Id;
        store.MarkRetried(id);
        Assert.True(store.Flush(FlushCapMs));
        Assert.Equal(1, store.CountRows("script_state_retried"));

        clock.Now = clock.Now.AddDays(2);
        store.PruneNow();
        Assert.True(store.Flush(FlushCapMs));

        Assert.Equal(0, store.CountRows("script_state_rejected"));
        Assert.Equal(0, store.CountRows("script_state_retried"));
    }

    [Fact]
    public void AKeepTimeOfZeroKeepsEverySetAsideRow()
    {
        using var dir = new TempFolder();
        var clock = new Clock();
        using SqliteStateStore store = NewStore(dir, new RecordingLog(), new StateStoreOptions { SetAsideKeepDays = 0, Clock = () => clock.Now });
        UUID item = UUID.Random(), asset = UUID.Random();
        store.Save(item, asset, new byte[] { 1 });
        store.Reject(item, "bad");
        Assert.True(store.Flush(FlushCapMs));

        clock.Now = clock.Now.AddDays(4000);
        store.PruneNow();
        Assert.True(store.Flush(FlushCapMs));

        Assert.Equal("bad", store.RejectedReason(item));
    }

    [Fact]
    public void ASaveThatArrivesAfterTheStoreIsClosedIsLoggedOnceAsAWarning()
    {
        using var dir = new TempFolder();
        var log = new RecordingLog();
        SqliteStateStore store = NewStore(dir, log, new StateStoreOptions());
        store.Dispose();

        store.Save(UUID.Random(), UUID.Random(), new byte[] { 1 });
        store.Save(UUID.Random(), UUID.Random(), new byte[] { 2 });

        Assert.Single(log.Warnings);
        Assert.Contains("closed", log.Warnings.Single());
    }

    private static SLuaSettings Read(Action<IConfig> set, out RecordingLog log)
    {
        var source = new IniConfigSource();
        IConfig c = source.AddConfig(EngineIdentity.ConfigSection);
        c.Set("Enabled", "true");
        set(c);
        log = new RecordingLog();
        return SLuaSettings.Read(source, log);
    }

    [Fact]
    public void TheNewKeysDefaultToThreeRetries250msAndThirtyDays()
    {
        SLuaSettings s = Read(_ => { }, out RecordingLog log);
        Assert.Equal(3, s.StateWriteRetries);
        Assert.Equal(250, s.StateWriteRetryDelayMs);
        Assert.Equal(30, s.StateSetAsideKeepDays);
        Assert.Empty(log.Lines);
    }

    [Theory]
    [InlineData("StateWriteRetries", "21", 3)]
    [InlineData("StateWriteRetries", "-1", 3)]
    [InlineData("StateWriteRetryDelayMs", "60001", 250)]
    [InlineData("StateSetAsideKeepDays", "36501", 30)]
    [InlineData("StateSetAsideKeepDays", "x", 30)]
    public void ANewKeyOutOfRangeIsLoggedOnceAndTheDefaultUsed(string key, string value, int expected)
    {
        SLuaSettings s = Read(c => c.Set(key, value), out RecordingLog log);
        Assert.Equal(expected, key switch { "StateWriteRetries" => s.StateWriteRetries, "StateWriteRetryDelayMs" => s.StateWriteRetryDelayMs, _ => s.StateSetAsideKeepDays });
        Assert.Single(log.Warnings);
    }

    [Fact]
    public void TheNewKeysCanBeSet()
    {
        SLuaSettings s = Read(c => { c.Set("StateWriteRetries", "0"); c.Set("StateWriteRetryDelayMs", "0"); c.Set("StateSetAsideKeepDays", "0"); }, out _);
        Assert.Equal(0, s.StateWriteRetries);
        Assert.Equal(0, s.StateWriteRetryDelayMs);
        Assert.Equal(0, s.StateSetAsideKeepDays);
    }
}
