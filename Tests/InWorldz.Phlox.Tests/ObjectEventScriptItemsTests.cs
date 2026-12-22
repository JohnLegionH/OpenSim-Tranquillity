/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using OpenMetaverse;
using OpenSim.Framework;
using OpenSim.Region.Framework.Scenes;
using OpenSim.Region.ScriptEngine.Shared;
using Phlox.ScriptEngine;
using Xunit;

namespace InWorldz.Phlox.Tests;

/// <summary>
/// An object event goes to the script items of its prim. Finding them must not copy the whole inventory, and must
/// give the same items in the same order as walking a copy of it did.
/// </summary>
public class ObjectEventScriptItemsTests
{
    private const string Listener = @"
default
{
    state_entry() { llSay(0, ""ready""); }
    changed(integer c) { llSay(0, llGetScriptName() + "" "" + (string)c); }
}";

    private readonly ITestOutputHelper _out;
    public ObjectEventScriptItemsTests(ITestOutputHelper o) => _out = o;

    private static TaskInventoryItem Item(int type, string name) => new()
    {
        ItemID = UUID.Random(), AssetID = UUID.Random(), Name = name, Type = type, InvType = type,
    };

    private static TaskInventoryItem Add(SceneObjectPart part, int type, string name)
    {
        var item = Item(type, name);
        part.Inventory.AddInventoryItem(item, false);
        return item;
    }

    private static EventParams Changed(int c) => new("changed", new object[] { c }, new DetectParams[0]);

    /// <summary>Delivers <paramref name="count"/> events to the prim on this thread, as its lane's work item does.</summary>
    private static void Drain(SchedulerHarness h, int count)
    {
        const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var lanes = (Dictionary<uint, Queue<(SceneObjectPart, EventParams)>>)typeof(PhloxEngine)
            .GetField("m_PrimLanes", Hidden)!.GetValue(h.Engine)!;
        var lane = new Queue<(SceneObjectPart, EventParams)>();
        for (int i = 0; i < count; i++) lane.Enqueue((h.Prim, Changed(1)));
        lock (lanes) lanes[h.Prim.LocalId] = lane;
        typeof(PhloxEngine).GetMethod("DrainPrimLane", Hidden)!
            .CreateDelegate<Action<uint>>(h.Engine)(h.Prim.LocalId);
    }

    [Fact]
    public void DeliveringAnEventDoesNotCopyThePrimsInventory()
    {
        using var h = new SchedulerHarness();
        // 50 items, 2 of them scripts. No script runs, so the figure is the delivery's own.
        for (int i = 0; i < 24; i++) Add(h.Prim, (int)AssetType.Notecard, "note " + i);
        Add(h.Prim, (int)AssetType.LSLText, "script a");
        for (int i = 0; i < 24; i++) Add(h.Prim, (int)AssetType.Object, "object " + i);
        Add(h.Prim, (int)AssetType.LSLText, "script b");
        Assert.Equal(50, h.Prim.TaskInventory.Count);

        const int Events = 200;
        Drain(h, Events);   // warm up: first-use allocations are not per event

        // The queue of events is made outside the measured part.
        const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var lanes = (Dictionary<uint, Queue<(SceneObjectPart, EventParams)>>)typeof(PhloxEngine)
            .GetField("m_PrimLanes", Hidden)!.GetValue(h.Engine)!;
        var lane = new Queue<(SceneObjectPart, EventParams)>();
        for (int i = 0; i < Events; i++) lane.Enqueue((h.Prim, Changed(1)));
        lock (lanes) lanes[h.Prim.LocalId] = lane;
        var drain = typeof(PhloxEngine).GetMethod("DrainPrimLane", Hidden)!.CreateDelegate<Action<uint>>(h.Engine);

        long before = GC.GetAllocatedBytesForCurrentThread();
        drain(h.Prim.LocalId);
        long perEvent = (GC.GetAllocatedBytesForCurrentThread() - before) / Events;

        _out.WriteLine("bytes allocated per event: " + perEvent);
        // Posting to two scripts costs well under this; a copy of 50 items costs far more.
        Assert.True(perEvent < 2000, "bytes allocated per event: " + perEvent);
    }

    [Fact]
    public void TheRecipientsAreTheScriptItemsInTheInventorysOwnOrder()
    {
        using var h = new SchedulerHarness();
        var made = new List<TaskInventoryItem>();
        for (int i = 0; i < 12; i++)
            made.Add(Add(h.Prim, i % 3 == 0 ? (int)AssetType.LSLText : i % 3 == 1 ? 10 : (int)AssetType.Notecard, "item " + i));
        // Removed entries are reused by later adds, so the order is not simply the order of adding.
        h.Prim.Inventory.RemoveInventoryItem(made[1].ItemID);
        h.Prim.Inventory.RemoveInventoryItem(made[6].ItemID);
        Add(h.Prim, (int)AssetType.LSLText, "late a");
        Add(h.Prim, (int)AssetType.Object, "late b");
        Add(h.Prim, (int)AssetType.LSLText, "late c");

        var copy = (TaskInventoryDictionary)h.Prim.TaskInventory.Clone();
        var expected = copy.Values.Where(i => i.Type == (int)AssetType.LSLText || i.Type == 10).Select(i => i.ItemID).ToList();

        Assert.Equal(expected, LSLSystemAPI.ScriptItemsIn(new[] { h.Prim }));
    }

    [Fact]
    public void EveryScriptInThePrimGetsTheEventOnce()
    {
        using var h = new SchedulerHarness();
        var a = h.RezScript(Listener);
        Add(h.Prim, (int)AssetType.Notecard, "note");
        var b = h.RezScript(Listener);
        Add(h.Prim, (int)AssetType.Object, "object");
        Assert.True(h.PumpUntil(() => h.Said.Count(s => s == "ready") == 2), string.Join(" | ", h.Said));

        h.Engine.PostObjectEvent(h.Prim.LocalId, Changed(7));
        string[] want = { h.Prim.Inventory.GetInventoryItem(a).Name + " 7", h.Prim.Inventory.GetInventoryItem(b).Name + " 7" };
        Assert.True(h.PumpUntil(() => want.All(h.Said.Contains)), string.Join(" | ", h.Said));
        foreach (var line in want) Assert.Single(h.Said, s => s == line);
    }

    [Fact]
    public void AnInventoryThatChangesWhileEventsAreDeliveredDoesNoHarm()
    {
        using var h = new SchedulerHarness();
        var a = h.RezScript(Listener);
        Assert.True(h.PumpUntil(() => h.Said.Contains("ready")), string.Join(" | ", h.Said));
        string name = h.Prim.Inventory.GetInventoryItem(a).Name;

        Exception failure = null;
        using var stop = new CancellationTokenSource();
        var churn = new Thread(() =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    // The dictionary itself, under its write lock: no changed event of the churn's own.
                    var inventory = h.Prim.TaskInventory;
                    var item = Item((int)AssetType.Notecard, "churn");
                    inventory.LockItemsForWrite(true);
                    try { inventory.Add(item.ItemID, item); }
                    finally { inventory.LockItemsForWrite(false); }
                    inventory.LockItemsForWrite(true);
                    try { inventory.Remove(item.ItemID); }
                    finally { inventory.LockItemsForWrite(false); }
                }
            }
            catch (Exception e) { failure = e; }
        });
        churn.Start();
        try
        {
            for (int i = 1; i <= 40; i++) h.Engine.PostObjectEvent(h.Prim.LocalId, Changed(i));
            Assert.True(h.PumpUntil(() => h.Said.Contains(name + " 40")), string.Join(" | ", h.Said));
        }
        finally
        {
            stop.Cancel();
            churn.Join();
        }

        Assert.Null(failure);
        // Only the test's own values: the region's start raises a changed of its own.
        var sent = Enumerable.Range(1, 40).Select(i => name + " " + i).ToArray();
        var got = h.Said.Where(sent.Contains).ToArray();
        Assert.Equal(sent, got);
    }
}
