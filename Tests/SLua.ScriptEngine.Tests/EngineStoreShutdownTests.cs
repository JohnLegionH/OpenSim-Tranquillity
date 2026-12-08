/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using Nini.Config;
using OpenSim.Region.Framework.Scenes;
using OpenSim.Tests.Common;
using Xunit;

namespace SLua.ScriptEngine.Tests;

/// <summary>
/// The engine that made its own state database answers the region, the loader and the workers from threads of their own. When the
/// region goes, they must be answered from the empty store before the database is closed under them, not after.
/// </summary>
public class EngineStoreShutdownTests
{
    [Fact]
    public void TheEngineAnswersFromTheEmptyStoreBeforeItsOwnDatabaseIsClosed()
    {
        using var dir = new TempFolder();
        Scene scene = new SceneHelpers().SetupScene();
        var engine = new SLuaEngine(new RecordingLog(), (settings, log) => true, null, (settings, log, s) => new RecordingLoader(), makesItsStore: true);
        var source = new IniConfigSource();
        IConfig slua = source.AddConfig(EngineIdentity.ConfigSection);
        slua.Set("Enabled", "true");
        slua.Set("WarmUp", "false");
        slua.Set("ScriptEnginesPath", dir.Path);
        engine.Initialise(source);
        engine.AddRegion(scene);
        Assert.IsType<SqliteStateStore>(engine.StoreInUse);

        ISavedStateStore seenWhenClosing = null;
        engine.OwnedStoreClosing = () => seenWhenClosing = engine.StoreInUse;
        engine.RemoveRegion(scene);

        Assert.IsType<EmptyStateStore>(seenWhenClosing);
        Assert.IsType<EmptyStateStore>(engine.StoreInUse);
    }
}
