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
/// A script is taken out of its prim while the loader's thread is still making it. The region's remove event finds no record to
/// drop yet, so the script the loader goes on to finish must be refused there: it must not start, and it must not stay in the scheduler.
/// </summary>
[Collection("native-library")]
public class EngineRemoveWhileLoadingTests
{
    private const string Counting = "while true do ossl.Count() coroutine.yield() end";

    [RequiresNativeFact]
    public void AScriptRemovedWhileItIsBeingMadeDoesNotStartAndDoesNotStayInTheScheduler()
    {
        using var rig = new EngineRig();
        using var removed = new ManualResetEventSlim();
        UUID item = UUID.Random();
        rig.Engine.AfterScriptAdded = id =>
        {
            // The region thread's remove, run in the window between the loader's check and the script becoming visible.
            rig.Scene.EventManager.TriggerRemoveScript(rig.LocalId, id);
            removed.Set();
        };

        rig.Rez(EngineRig.Slua(Counting), item: item);

        Assert.True(removed.Wait(TimeSpan.FromSeconds(30)), "the loader reached the script");
        Assert.True(SchedulerHarness.WaitFor(() => rig.Scheduler.GetStats().Scripts == 0), "the script left the scheduler");
        Assert.False(rig.Engine.HasScript(item, out _));
        Assert.Equal(0, rig.CountOf(item)); // it never ran
    }
}
