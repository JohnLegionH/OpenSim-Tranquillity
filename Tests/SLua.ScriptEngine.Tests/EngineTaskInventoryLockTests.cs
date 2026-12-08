/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using Nini.Config;
using OpenMetaverse;
using OpenSim.Framework;
using OpenSim.Region.Framework.Scenes;
using OpenSim.Tests.Common;
using Xunit;

namespace SLua.ScriptEngine.Tests;

/// <summary>
/// A script deleted from its prim is removed inside SceneObjectPartInventory.RemoveInventoryItem, which raises the remove-script event
/// while it holds the prim's task-inventory write lock. The engine's handler must not ask the inventory for the item through its read
/// lock: TaskInventoryDictionary answers a read lock requested by the thread that holds the write lock by logging a recursive lock
/// request and giving the write lock up.
/// </summary>
public class EngineTaskInventoryLockTests
{
    private sealed class Rig : IDisposable
    {
        public readonly TempFolder Dir = new();
        public readonly Scene Scene = new SceneHelpers().SetupScene();
        public readonly RecordingLog Log = new();
        public readonly RecordingLoader Loader = new();
        public readonly SqliteStateStore Store;
        public readonly SLuaEngine Engine;

        public Rig()
        {
            Store = new SqliteStateStore(System.IO.Path.Combine(Dir.Path, "state", "script_state.db"), EngineIdentity.EngineName);
            Engine = new SLuaEngine(Log, (settings, log) => true, Store, (settings, log, scene) => Loader);
            var source = new IniConfigSource();
            IConfig slua = source.AddConfig(EngineIdentity.ConfigSection);
            slua.Set("Enabled", "true");
            slua.Set("WarmUp", "false");
            Engine.Initialise(source);
            Engine.AddRegion(Scene);
        }

        /// <summary>An object with one SLua script in its root prim, rezzed to the engine, with a saved row for it.</summary>
        public (SceneObjectGroup Group, TaskInventoryItem Item) ObjectWithScript()
        {
            SceneObjectGroup group = SceneHelpers.AddSceneObject(Scene);
            SceneObjectPart part = group.RootPart;
            const string Source = "--!slua\nprint(1)\n";
            TaskInventoryItem item = TaskInventoryHelpers.AddScript(Scene.AssetService, part, "script", Source);
            Scene.EventManager.TriggerRezScript(part.LocalId, item.ItemID, Source, 0, false, "SLua", 0);
            Store.Save(item.ItemID, item.AssetID, new ScriptStateRecord { Engine = EngineIdentity.EngineName }.Encode());
            Assert.True(Store.Flush());
            return (group, item);
        }

        public void Dispose()
        {
            Engine.RemoveRegion(Scene);
            Store.Dispose();
            Dir.Dispose();
        }
    }

    [Fact]
    public void DeletingAScriptFromAPrim_KeepsThePrimsTaskInventoryWriteLockHeld()
    {
        using var rig = new Rig();
        (SceneObjectGroup group, TaskInventoryItem item) = rig.ObjectWithScript();
        SceneObjectPart part = group.RootPart;

        // A handler that runs after the engine's, still inside the removal. Another thread's read of the inventory must stay blocked:
        // had the engine's read lock made TaskInventoryDictionary give up the write lock, that read would go through.
        bool readerBlocked = false;
        rig.Scene.EventManager.OnRemoveScript += (localID, itemID) =>
        {
            var reader = Task.Run(() => part.Inventory.GetInventoryItem(UUID.Random()));
            readerBlocked = !reader.Wait(TimeSpan.FromMilliseconds(300)); // proving that something does not happen takes a real wait
        };

        Assert.Equal((int)InventoryType.LSL, part.Inventory.RemoveInventoryItem(item.ItemID));

        Assert.True(readerBlocked);
    }

    [Fact]
    public void DeletingAScriptFromAPrim_DeletesItsSavedRow()
    {
        using var rig = new Rig();
        (SceneObjectGroup group, TaskInventoryItem item) = rig.ObjectWithScript();

        group.RootPart.Inventory.RemoveInventoryItem(item.ItemID);
        Assert.True(rig.Store.Flush());

        Assert.False(rig.Store.HasSavedState(item.ItemID, item.AssetID));
    }

    [Fact]
    public void ScriptsTakenOutWithTheirObject_KeepTheirRowUntilTheObjectLeavesTheScene()
    {
        using var rig = new Rig();
        (SceneObjectGroup group, TaskInventoryItem item) = rig.ObjectWithScript();

        group.RootPart.Inventory.RemoveScriptInstances(true); // the item stays in its prim
        Assert.True(rig.Store.Flush());
        Assert.True(rig.Store.HasSavedState(item.ItemID, item.AssetID));

        rig.Scene.DeleteSceneObject(group, false);
        Assert.True(rig.Store.Flush());
        Assert.False(rig.Store.HasSavedState(item.ItemID, item.AssetID));
    }

    [Fact]
    public void AScriptRezzedAgainAfterASave_KeepsItsRowWhenItsObjectLeavesTheScene()
    {
        using var rig = new Rig();
        (SceneObjectGroup group, TaskInventoryItem item) = rig.ObjectWithScript();
        SceneObjectPart part = group.RootPart;

        // A save of the script: its instance goes while the item stays in the prim, and the script is rezzed again.
        part.Inventory.RemoveScriptInstance(item.ItemID, false);
        rig.Scene.EventManager.TriggerRezScript(part.LocalId, item.ItemID, "--!slua\nprint(1)\n", 0, false, "SLua", 0);

        // The object then leaves the scene (a crossing, a detach): the running script's state is not this object's leftover.
        rig.Scene.EventManager.TriggerObjectBeingRemovedFromScene(group);
        Assert.True(rig.Store.Flush());

        Assert.True(rig.Store.HasSavedState(item.ItemID, item.AssetID));
    }
}
