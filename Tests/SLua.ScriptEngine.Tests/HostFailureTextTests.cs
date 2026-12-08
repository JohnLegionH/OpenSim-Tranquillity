/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using OpenMetaverse;
using SLua.ScriptEngine.Bindings;
using Xunit;

namespace SLua.ScriptEngine.Tests;

/// <summary>
/// A host function that fails with an exception of the server's own (a file, a database, a socket) must not hand that exception's type,
/// message or stack to the script or to its owner: they can carry server paths or SQL text. The script sees a plain message; the
/// whole exception goes to the region log. Serial with the other engine tests: the warm-up they share is process-wide.
/// </summary>
[Collection("native-library")]
public class HostFailureTextTests
{
    private const string Secret = "injected failure at /srv/example/private/store.db";

    private static EngineRig RigWithAFailingFunction() =>
        new EngineRig(tweak: o =>
        {
            Func<Vm> previous = o.VmFactory;
            o.VmFactory = () =>
            {
                Vm vm = previous();
                vm.Register("ossl", "Boom", (tag, a) => throw new InvalidOperationException(Secret));
                return vm;
            };
        });

    private static void AssertPlain(string text)
    {
        Assert.DoesNotContain("InvalidOperationException", text);
        Assert.DoesNotContain("Exception", text);
        Assert.DoesNotContain("/srv/example", text);
        Assert.DoesNotContain("store.db", text);
        Assert.DoesNotContain("injected failure", text);
        Assert.DoesNotContain(" at ", text);
    }

    [RequiresNativeFact]
    public void AScriptThatCatchesAFailingHostFunctionReadsPlainText()
    {
        using var rig = RigWithAFailingFunction();
        UUID item = rig.Rez(EngineRig.Slua("local ok, err = pcall(ossl.Boom)\nossl.Mark(tostring(err))\n"));
        Assert.True(SchedulerHarness.WaitFor(() => rig.MarksOf(item).Length == 1));

        string seen = rig.MarksOf(item)[0];

        Assert.Contains("host function failed", seen);
        AssertPlain(seen);
    }

    [RequiresNativeFact]
    public void AFailingHostFunctionTheScriptDoesNotCatchTellsTheOwnerPlainText()
    {
        using var rig = RigWithAFailingFunction();
        UUID item = rig.Rez(EngineRig.Slua("ossl.Boom()\n"));
        Assert.True(SchedulerHarness.WaitFor(() => rig.Messages.Shouts.Length >= 1));

        foreach (var shout in rig.Messages.Shouts)
            AssertPlain(shout.Text);
    }

    [RequiresNativeFact]
    public void TheWholeExceptionGoesToTheRegionLog()
    {
        using var rig = RigWithAFailingFunction();
        UUID item = rig.Rez(EngineRig.Slua("local ok, err = pcall(ossl.Boom)\nossl.Mark('done')\n"));
        Assert.True(SchedulerHarness.WaitFor(() => rig.MarksOf(item).Contains("done")));

        string[] errors = rig.Log.Errors.ToArray();

        Assert.Contains(errors, l => l.Contains("InvalidOperationException") && l.Contains(Secret) && l.Contains("ossl.Boom"));
    }
}
