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
/// The engine with scripts in real prims of a scene: a script deleted from its prim, and a script item that carries the
/// viewer's compile target. The loader is a recorder.
/// </summary>
public class EngineInSceneTests
{
    private sealed class Rig : IDisposable
    {
        public readonly Scene Scene = new SceneHelpers().SetupScene();
        public readonly RecordingLog Log = new();
        public readonly RecordingLoader Loader = new();
        public readonly SLuaEngine Engine;
        public readonly List<UUID> Removed = new();

        public Rig()
        {
            Engine = new SLuaEngine(Log, (settings, log) => true, (settings, log, scene) => Loader);
            var source = new IniConfigSource();
            source.AddConfig(EngineIdentity.ConfigSection).Set("Enabled", "true");
            Engine.Initialise(source);
            Engine.AddRegion(Scene);
            Engine.OnScriptRemoved += Removed.Add;
        }

        /// <summary>An object in the scene with one SLua script in its root prim, rezzed to the engine.</summary>
        public (SceneObjectGroup Group, TaskInventoryItem Item) ObjectWithScript(uint flags = 0, string engine = "SLua")
        {
            SceneObjectGroup group = SceneHelpers.AddSceneObject(Scene);
            SceneObjectPart part = group.RootPart;
            const string Source = "--!slua\nprint(1)\n";
            TaskInventoryItem item = TaskInventoryHelpers.AddScript(Scene.AssetService, part, "script", Source);
            part.Inventory.GetInventoryItem(item.ItemID).Flags = flags; // the item the prim holds
            Scene.EventManager.TriggerRezScript(part.LocalId, item.ItemID, Source, 0, false, engine, 0);
            return (group, item);
        }

        public void Dispose() => Engine.RemoveRegion(Scene);
    }

    [Fact]
    public void DeletingAScriptFromAPrimLetsItGoAndKeepsThePrimsInventoryLocked()
    {
        using var rig = new Rig();
        (SceneObjectGroup group, TaskInventoryItem item) = rig.ObjectWithScript();
        SceneObjectPart part = group.RootPart;

        // A handler that runs after the engine's, still inside the removal. Another thread's read of the inventory must stay
        // blocked: had the engine's handler taken the read lock, TaskInventoryDictionary would have given up the write lock.
        bool readerBlocked = false;
        rig.Scene.EventManager.OnRemoveScript += (localID, itemID) =>
        {
            var reader = Task.Run(() => part.Inventory.GetInventoryItem(UUID.Random()));
            readerBlocked = !reader.Wait(TimeSpan.FromMilliseconds(300)); // proving that something does not happen takes a real wait
        };

        Assert.Equal((int)InventoryType.LSL, part.Inventory.RemoveInventoryItem(item.ItemID));

        Assert.True(readerBlocked);
        Assert.Contains(item.ItemID, rig.Loader.Disowned);
        Assert.Equal(new[] { item.ItemID }, rig.Removed);
    }

    [Theory]
    [InlineData(ScriptCompileTarget.Luau, (uint)ScriptCompileTarget.Luau)]
    [InlineData(ScriptCompileTarget.LslOnLuau, ScriptCompileTargets.LslOnLuauFlag)]
    public void AnItemWithTheViewersCompileTargetIsLoadedWithThatTarget(ScriptCompileTarget target, uint flags)
    {
        using var rig = new Rig();
        (_, TaskInventoryItem item) = rig.ObjectWithScript(flags);

        LoadRequest posted = Assert.Single(rig.Loader.Posted);
        Assert.Equal(item.ItemID, posted.ItemID);
        Assert.Equal(target, posted.Target);
        Assert.Equal(item.AssetID, posted.AssetID);
    }

    [Fact]
    public void AnItemWithACompileTargetThatTheRegionGaveToAnotherEngineIsLetGo()
    {
        using var rig = new Rig();
        (_, TaskInventoryItem item) = rig.ObjectWithScript((uint)ScriptCompileTarget.Luau, engine: "InWorldz.Phlox");

        Assert.Empty(rig.Loader.Posted);
        Assert.Contains(item.ItemID, rig.Loader.Disowned);
    }

    [Fact]
    public void TheLogSaysOnceThatScriptsDoNotRunYet()
    {
        using var rig = new Rig();
        rig.ObjectWithScript();
        rig.ObjectWithScript();

        Assert.Single(rig.Log.Warnings, l => l.Contains("does not run them yet"));
    }
}
