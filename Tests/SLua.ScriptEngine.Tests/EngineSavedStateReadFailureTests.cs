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
/// The region asks every engine whether it holds saved state for a script, and gives the script to an engine that says yes. When
/// the engine's database cannot be read, it keeps the scripts it already runs, and must not claim every other script of the region.
/// </summary>
public class EngineSavedStateReadFailureTests
{
    private sealed class Rig : IDisposable
    {
        public readonly TempFolder Dir = new();
        public readonly Scene Scene = new SceneHelpers().SetupScene();
        public readonly SqliteStateStore Store;
        public readonly SLuaEngine Engine;

        public Rig()
        {
            Store = new SqliteStateStore(System.IO.Path.Combine(Dir.Path, "state", "script_state.db"), EngineIdentity.EngineName);
            Engine = new SLuaEngine(new RecordingLog(), (settings, log) => true, Store, (settings, log, scene) => new RecordingLoader());
            var source = new IniConfigSource();
            IConfig slua = source.AddConfig(EngineIdentity.ConfigSection);
            slua.Set("Enabled", "true");
            slua.Set("WarmUp", "false");
            Engine.Initialise(source);
            Engine.AddRegion(Scene);
        }

        public void Dispose()
        {
            Engine.RemoveRegion(Scene);
            Store.Dispose();
            Dir.Dispose();
        }
    }

    [Fact]
    public void AnUnreadableDatabaseDoesNotClaimAScriptTheEngineDoesNotHold()
    {
        using var rig = new Rig();
        rig.Store.FailReadFor = id => true;

        Assert.False(rig.Engine.HasSavedScriptState(UUID.Random(), UUID.Random()));
    }

    [Fact]
    public void AnUnreadableDatabaseKeepsAScriptTheEngineHolds()
    {
        using var rig = new Rig();
        SceneObjectGroup group = SceneHelpers.AddSceneObject(rig.Scene);
        const string Source = "--!slua\nprint(1)\n";
        TaskInventoryItem item = TaskInventoryHelpers.AddScript(rig.Scene.AssetService, group.RootPart, "script", Source);
        rig.Scene.EventManager.TriggerRezScript(group.RootPart.LocalId, item.ItemID, Source, 0, false, "SLua", 0);
        rig.Store.FailReadFor = id => true;

        Assert.True(rig.Engine.HasSavedScriptState(item.ItemID, item.AssetID));
    }

    [Fact]
    public void ARowTheEngineHoldsIsStillAnswered()
    {
        using var rig = new Rig();
        UUID item = UUID.Random(), asset = UUID.Random();
        rig.Store.Save(item, asset, new ScriptStateRecord { Engine = EngineIdentity.EngineName }.Encode());
        Assert.True(rig.Store.Flush());

        Assert.True(rig.Engine.HasSavedScriptState(item, asset));
        Assert.False(rig.Engine.HasSavedScriptState(UUID.Random(), UUID.Random()));
    }
}
