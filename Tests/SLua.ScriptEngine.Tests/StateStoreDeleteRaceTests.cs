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
/// A worker that is partway through a save pass can still hand over a script's state after the script was removed and its row
/// deleted. Both go through the one writer in the order they were queued, so without a rule the row would be written again and stay.
/// The tests queue the two calls in that order by hand, so the interleaving is the same on every run.
/// </summary>
public class StateStoreDeleteRaceTests
{
    /// <summary>A generous cap: on a machine busy with other work one commit to disk has taken over ten seconds.</summary>
    private const int FlushCapMs = 60_000;

    private static SqliteStateStore NewStore(TempFolder dir) => new SqliteStateStore(System.IO.Path.Combine(dir.Path, "state.db"), "SLua");

    [Fact]
    public void ASaveThatArrivesAfterTheDeleteDoesNotBringTheRowBack()
    {
        using var dir = new TempFolder();
        UUID item = UUID.Random(), asset = UUID.Random();
        using SqliteStateStore store = NewStore(dir);
        store.Save(item, asset, new byte[] { 1 });
        Assert.True(store.Flush(FlushCapMs));

        store.Delete(item);
        store.Save(item, asset, new byte[] { 2 }); // the worker's save of the removed script, queued behind the delete

        Assert.False(store.HasSavedState(item, asset));
        Assert.True(store.Flush(FlushCapMs));
        Assert.False(store.HasSavedState(item, asset));
        Assert.Null(store.Load(item, asset));
    }

    [Fact]
    public void ADeletedItemThatLoadsAgainSavesAsBefore()
    {
        using var dir = new TempFolder();
        UUID item = UUID.Random(), asset = UUID.Random();
        using SqliteStateStore store = NewStore(dir);
        store.Save(item, asset, new byte[] { 1 });
        store.Delete(item);

        store.Loading(item);
        store.Save(item, asset, new byte[] { 3 });

        Assert.True(store.Flush(FlushCapMs));
        Assert.Equal(new byte[] { 3 }, store.Load(item, asset));
    }

    [Fact]
    public void TheListOfDeletedItemsIsBounded()
    {
        using var dir = new TempFolder();
        using SqliteStateStore store = NewStore(dir);
        UUID first = UUID.Random(), asset = UUID.Random();
        store.Delete(first);
        for (int i = 0; i < SqliteStateStore.MaxRememberedRemovals; i++)
            store.Delete(UUID.Random());
        Assert.True(store.RememberedRemovals <= SqliteStateStore.MaxRememberedRemovals);

        store.Save(first, asset, new byte[] { 1 }); // the oldest mark has been let go, so this save is taken

        Assert.True(store.Flush(FlushCapMs));
        Assert.Equal(new byte[] { 1 }, store.Load(first, asset));
    }
}
