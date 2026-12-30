/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */


using System.Text.RegularExpressions;
using InWorldz.Phlox.Compiler;
using OpenMetaverse;
using SLua.ScriptEngine.Bindings;
using Xunit;

namespace SLua.ScriptEngine.Tests;

/// <summary>Phlox's constants that the runtime does not have, given to the library with the host list.</summary>
[Collection("native-library")]
public class HostConstantTests
{
    private static readonly Regex Line = new(@"^const integer (\w+) = (-?\d+|0x[0-9A-Fa-f]+)$");
    private static readonly Regex Builtin = new(@"^const (\w+) (\w+) = (.*?)\s*$");

    private static uint Number(string text) => text.StartsWith("0x", StringComparison.Ordinal)
        ? Convert.ToUInt32(text, 16) : unchecked((uint)long.Parse(text, System.Globalization.CultureInfo.InvariantCulture));

    private static Dictionary<string, (string Type, string Value)> Runtime() =>
        File.ReadAllLines(LlBindingGeneratorTests.BuiltinsPath()).Select(l => Builtin.Match(l)).Where(m => m.Success)
            .ToDictionary(m => m.Groups[2].Value, m => (m.Groups[1].Value, m.Groups[3].Value), StringComparer.Ordinal);

    [Fact]
    public void TheTableHoldsExactlyPhloxsConstantsTheRuntimeLacksWithPhloxsValues()
    {
        var runtime = Runtime();
        var expected = DefaultConstants.Constants.Values.Where(c => !runtime.ContainsKey(c.Name))
            .Select(c => $"{c.Name} {Number(c.ConstValue)}").OrderBy(s => s, StringComparer.Ordinal).ToArray();
        var table = OsBindings.HostConstantLines.Select(l => Line.Match(l)).ToArray();
        Assert.All(table, m => Assert.True(m.Success));
        Assert.NotEmpty(table);
        Assert.Equal(expected, table.Select(m => $"{m.Groups[1].Value} {Number(m.Groups[2].Value)}").OrderBy(s => s, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void TheNamesLeftOutAreThoseWhoseValueDiffersFromTheRuntimes()
    {
        var runtime = Runtime();
        var differ = DefaultConstants.Constants.Values
            .Where(c => runtime.TryGetValue(c.Name, out var r) && r.Type == "integer" && Number(r.Value) != Number(c.ConstValue))
            .Select(c => c.Name).OrderBy(s => s, StringComparer.Ordinal).ToArray();
        Assert.Equal(differ, OsBindings.ConstantsNotPassed.OrderBy(s => s, StringComparer.Ordinal).ToArray());
        Assert.Equal(6, differ.Length);
        Assert.All(differ, n => Assert.StartsWith("ESTATE_ACCESS_", n));
    }

    [RequiresNativeFact]
    public void TheLibraryTakesTheWholeHostList()
    {
        RealLibrary.Load();
        OsBindings.ApplyHostList(); // throws when the library refuses any line
        Assert.Contains("\nconst integer WEATHER_SET = 1", "\n" + OsBindings.HostList);
    }

    private static string[] Changed()
    {
        string[] lines = (string[])OsBindings.HostConstantLines.Clone();
        int i = Array.IndexOf(lines, "const integer WEATHER_SET = 1");
        Assert.True(i >= 0);
        lines[i] = "const integer WEATHER_SET = 2";
        return lines;
    }

    [Fact]
    public void AChangedConstantValueCompilesACachedScriptAgain()
    {
        using var dir = new TempFolder();
        int calls = 0;
        NativeCompile native = (text, lsl) => { calls++; return new byte[] { 1 }; };
        ScriptCompiler Compiler(IEnumerable<string> constants) => new(null, native, null,
            new CompileCache(dir.Path, CompileCache.MakeStamp("runtime=abc api=5", SLuaEngine.ComputeBoundFunctionHash(constants))));
        using (var first = Compiler(OsBindings.HostConstantLines))
            Assert.True(first.Compile("x = WEATHER_SET").Success);
        using (var same = Compiler(OsBindings.HostConstantLines))
            Assert.True(same.Compile("x = WEATHER_SET").FromCache);
        using (var changed = Compiler(Changed()))
            Assert.False(changed.Compile("x = WEATHER_SET").FromCache);
        Assert.Equal(2, calls);
    }

    [RequiresNativeFact]
    public void AStateSavedUnderAnotherConstantValueIsNotRestored()
    {
        const string source = "n = (n or 0) + 1\nossl.Mark('start')\nLLEvents:on('changed', function(c) if c < 1000 then n = n + 1; ossl.Mark('n' .. n) end end)\n";
        using var dir = new TempFolder();
        string db = System.IO.Path.Combine(dir.Path, "state.db");
        UUID item = UUID.Random(), asset = UUID.Random();
        using (var store = new SqliteStateStore(db, "SLua"))
        {
            using (var rig = new EngineRig(store: store, tweak: o => o.ConstantsHash = OsBindings.HashConstants(OsBindings.HostConstantLines)))
            {
                rig.Rez(EngineRig.Slua(source), item: item, asset: asset);
                Assert.True(SchedulerHarness.WaitFor(() => rig.MarksOf(item).Contains("start")));
                rig.PostProbe(item, 1);
                Assert.True(SchedulerHarness.WaitFor(() => rig.MarksOf(item).Contains("n2")));
            }
            Assert.True(store.Flush());
        }

        using (var store = new SqliteStateStore(db, "SLua"))
        using (var rig = new EngineRig(store: store, tweak: o => o.ConstantsHash = OsBindings.HashConstants(Changed())))
        {
            rig.Rez(EngineRig.Slua(source), item: item, asset: asset);
            rig.WaitScheduled(item);
            Assert.True(SchedulerHarness.WaitFor(() => rig.MarksOf(item).Contains("start")), "the saved state was restored: " + string.Join(",", rig.MarksOf(item)));
            rig.PostProbe(item, 1);
            Assert.True(SchedulerHarness.WaitFor(() => rig.MarksOf(item).Contains("n2")));
            Assert.Contains(rig.Log.Lines, l => l.Contains("constants"));
        }
    }
}
