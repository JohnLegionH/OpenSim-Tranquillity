/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System.Globalization;
using InWorldz.Phlox.Glue;
using InWorldz.Phlox.Types;
using OpenMetaverse;
using SLua.ScriptEngine.Bindings;
using Xunit;

namespace SLua.ScriptEngine.Tests;

/// <summary>
/// The os, iw and bot functions: the table built from the LSL signatures of Phlox's compiler table (Defaults), the list the
/// library's LSL compiler is given, and the choice among the signatures of one name.
/// </summary>
public class OsBindingTests
{
    private static bool IsHostFunction(string name) =>
        (name.StartsWith("os") || name.StartsWith("iw") || name.StartsWith("bot")) && name.Length > 2;

    private static string Type(VarType t) => t.ToString().ToLowerInvariant();

    private static string[] CompilerTable() =>
        Defaults.AllMethods.Where(s => IsHostFunction(s.FunctionName))
            .Select(s => $"{Type(s.ReturnType)} {s.FunctionName}({string.Join(", ", s.ParamTypes.Select(Type))})")
            .OrderBy(x => x, StringComparer.Ordinal).ToArray();

    private static string[] BoundSignatures() =>
        OsBindings.All.SelectMany(f => f.Overloads)
            .Select(o => $"{o.ReturnType} {o.ApiName}({string.Join(", ", o.ParamTypes)})")
            .OrderBy(x => x, StringComparer.Ordinal).ToArray();

    /// <summary>
    /// Functions of Phlox's compiler table that SLua deliberately does not bind, each with its reason. Empty today: every
    /// function is bound. An entry must be a function the table has and the bindings lack (a stale entry fails below).
    /// </summary>
    private static readonly Dictionary<string, string> NotBoundOnPurpose = new(StringComparer.Ordinal);

    private static string[] TableNames() =>
        Defaults.AllMethods.Where(s => IsHostFunction(s.FunctionName)).Select(s => s.FunctionName)
            .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();

    [Fact]
    public void EveryFunctionOfPhloxsCompilerTableHasAnSLuaBindingOrIsExcludedWithAReason()
    {
        HashSet<string> bound = OsBindings.All.Select(f => f.ApiName).ToHashSet(StringComparer.Ordinal);
        string[] missing = TableNames().Where(n => !bound.Contains(n) && !NotBoundOnPurpose.ContainsKey(n)).ToArray();
        Assert.True(missing.Length == 0,
            "Phlox's compiler table has functions the SLua bindings lack (regenerate the bindings with the generator, or list the "
            + "function in NotBoundOnPurpose with its reason): " + string.Join(", ", missing));
    }

    [Fact]
    public void TheExclusionListHoldsOnlyFunctionsTheTableHasAndTheBindingsLack()
    {
        HashSet<string> table = TableNames().ToHashSet(StringComparer.Ordinal);
        HashSet<string> bound = OsBindings.All.Select(f => f.ApiName).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in NotBoundOnPurpose)
        {
            Assert.True(table.Contains(entry.Key), $"{entry.Key} is on the exclusion list but Phlox's compiler table no longer has it");
            Assert.False(bound.Contains(entry.Key), $"{entry.Key} is on the exclusion list but is bound now");
            Assert.False(string.IsNullOrWhiteSpace(entry.Value), $"{entry.Key} is on the exclusion list without a reason");
        }
    }

    [Fact]
    public void EverySignatureOfABoundFunctionIsBoundAsPhloxHasIt()
    {
        string[] table = CompilerTable().Where(sig => !NotBoundOnPurpose.Keys.Any(n => sig.Contains(" " + n + "("))).ToArray();
        Assert.Equal(table, BoundSignatures());
    }

    [Fact]
    public void ThereIsOneFunctionPerNameInOneOfThreeTables()
    {
        string[] names = TableNames().Where(n => !NotBoundOnPurpose.ContainsKey(n)).ToArray();
        Assert.Equal(names.Length, OsBindings.All.Length);
        Assert.Equal(names.Count(n => n.StartsWith("os")), OsBindings.All.Count(f => f.Table == "ossl"));
        Assert.Equal(names.Count(n => n.StartsWith("iw")), OsBindings.All.Count(f => f.Table == "iw"));
        Assert.Equal(names.Count(n => n.StartsWith("bot")), OsBindings.All.Count(f => f.Table == "bot"));
        OsFunction sha = Assert.Single(OsBindings.All, f => f.ApiName == "osSHA256");
        Assert.Equal("SHA256", sha.Name);
        Assert.Equal("ossl", sha.Table);
        OsFunction bot = Assert.Single(OsBindings.All, f => f.ApiName == "botCreateBot");
        Assert.Equal("CreateBot", bot.Name);
        Assert.Equal("bot", bot.Table);
        Assert.Equal("iw", Assert.Single(OsBindings.All, f => f.ApiName == "iwFormatTime").Table);
    }

    [Fact]
    public void TheHostListHasOneLinePerSignatureInTheScriptsTypesWithTheParameterNames()
    {
        string[] all = OsBindings.HostList.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        string[] lines = all.Where(l => !l.StartsWith("const ", StringComparison.Ordinal)).ToArray(); // the constants follow the functions
        Assert.Equal(BoundSignatures().Length, lines.Length);
        Assert.Contains("string osSHA256( string input )", lines);
        Assert.Contains("string osGetGridName()", lines);
        // key stays key (the C# interface cannot tell it from string) and the names are Phlox's
        Assert.Contains("key botCreateBot( string firstName, string lastName, string outfitName, vector startPosition, integer options )", lines);
        // both signatures of an overloaded name are listed
        Assert.Contains("void osNpcSay( key npc, string message )", lines);
        Assert.Contains("void osNpcSay( key npc, integer channel, string message )", lines);
        Assert.Equal(lines.Length, lines.Distinct().Count());
    }

    // ---- the choice among the signatures of one name (SLua: at call time) ----

    private static OsFunction Function(string api, params (string Ret, string[] Types)[] signatures) =>
        new OsFunction("ossl", api.Substring(2), api, signatures
            .Select(s => new BoundFunction(api.Substring(2), api, FunctionClass.NonBlocking, s.Ret, s.Types, (c, a) => null)).ToArray());

    private static string Chosen(OsFunction f, params Value[] args)
    {
        BoundFunction pick = OsBindings.Pick(f, args);
        Assert.NotNull(pick);
        return $"{pick.ReturnType} ({string.Join(", ", pick.ParamTypes)})";
    }

    [Fact]
    public void ASignatureOfTheCallsArgumentCountIsChosen()
    {
        OsFunction f = Function("osNpcSay", ("void", new[] { "key", "string" }), ("void", new[] { "key", "integer", "string" }));
        Assert.Equal("void (key, string)", Chosen(f, Value.Key("k"), Value.Str("hi")));
        Assert.Equal("void (key, integer, string)", Chosen(f, Value.Key("k"), Value.Int(0), Value.Str("hi")));
    }

    [Fact]
    public void SignaturesOfOneCountAreToldApartByTheTypesOfTheArguments()
    {
        OsFunction f = Function("osApproxEquals",
            ("integer", new[] { "float", "float" }), ("integer", new[] { "vector", "vector" }), ("integer", new[] { "rotation", "rotation" }));
        Assert.Equal("integer (float, float)", Chosen(f, Value.Num(1.5), Value.Num(2.5)));
        Assert.Equal("integer (vector, vector)", Chosen(f, Value.Vec(1, 2, 3), Value.Vec(1, 2, 3)));
        Assert.Equal("integer (rotation, rotation)", Chosen(f, Value.Rot(0, 0, 0, 1), Value.Rot(0, 0, 0, 1)));
    }

    [Fact]
    public void ThePickedSignatureGivesItsOwnReturnType()
    {
        OsFunction f = Function("osSlerp", ("rotation", new[] { "rotation", "rotation", "float" }), ("vector", new[] { "vector", "vector", "float" }));
        Assert.Equal("vector (vector, vector, float)", Chosen(f, Value.Vec(0, 0, 1), Value.Vec(1, 0, 0), Value.Num(0.5)));
    }

    [Fact]
    public void AnExactMatchBeatsOneThatNeedsWidening()
    {
        OsFunction f = Function("osFoo", ("void", new[] { "float" }), ("void", new[] { "integer" }));
        Assert.Equal("void (integer)", Chosen(f, Value.Int(3)));
        Assert.Equal("void (float)", Chosen(f, Value.Num(3.5)));
    }

    [Fact]
    public void AnIntegerReachesAFloatAndAStringAKeyWhenNothingIsExact()
    {
        Assert.Equal("void (float)", Chosen(Function("osFoo", ("void", new[] { "float" })), Value.Int(3)));
        Assert.Equal("void (key)", Chosen(Function("osFoo", ("void", new[] { "key" })), Value.Str("text")));
        Assert.Equal("void (string)", Chosen(Function("osFoo", ("void", new[] { "string" })), Value.Key("k")));
    }

    [Fact]
    public void TwoSignaturesOfTheSameScoreAreAnErrorNamingTheFunctionAndBoth()
    {
        OsFunction f = Function("osFoo", ("void", new[] { "key", "string" }), ("void", new[] { "string", "key" }));
        var e = Assert.Throws<ScriptArgumentException>(() => OsBindings.Pick(f, new[] { Value.Str("a"), Value.Str("b") }));
        Assert.Contains("osFoo", e.Message);
        Assert.Contains("osFoo(key, string)", e.Message);
        Assert.Contains("osFoo(string, key)", e.Message);
    }

    [Fact]
    public void ACallNoSignatureTakesIsAnErrorNamingTheFunctionAndWhatItTakes()
    {
        OsFunction f = Function("osTeleportAgent", ("void", new[] { "string", "string", "vector", "vector" }), ("void", new[] { "string", "vector", "vector" }));
        var wrongCount = Assert.Throws<ScriptArgumentException>(() => OsBindings.Pick(f, new[] { Value.Str("a") }));
        Assert.Contains("osTeleportAgent", wrongCount.Message);
        Assert.Contains("osTeleportAgent(string, vector, vector)", wrongCount.Message);
        Assert.Contains("(string)", wrongCount.Message); // what it was given
        var wrongType = Assert.Throws<ScriptArgumentException>(() => OsBindings.Pick(f, new[] { Value.Str("a"), Value.Int(1), Value.Int(2) }));
        Assert.Contains("osTeleportAgent", wrongType.Message);
        Assert.Contains("(string, integer, integer)", wrongType.Message);
    }

    [Fact]
    public void AFunctionWithOneSignatureNamesItsOwnMistakeToo()
    {
        OsFunction f = Function("osSHA256", ("string", new[] { "string" }));
        var e = Assert.Throws<ScriptArgumentException>(() => OsBindings.Pick(f, new[] { Value.Vec(1, 2, 3) }));
        Assert.Contains("osSHA256", e.Message);
    }
}

/// <summary>An SLua script and an LSL script call os, iw and bot functions through a fake ILSLSystemAPI that records the calls.</summary>
[Collection("native-library")]
public class OsCallTests
{
    private static string Fmt(object o) => o switch
    {
        null => "null",
        float f => f.ToString(CultureInfo.InvariantCulture),
        Vector3 v => $"<{Fmt(v.X)},{Fmt(v.Y)},{Fmt(v.Z)}>",
        Quaternion q => $"<{Fmt(q.X)},{Fmt(q.Y)},{Fmt(q.Z)},{Fmt(q.W)}>",
        LSLList l => "[" + string.Join(",", l.Data.Select(Fmt)) + "]",
        _ => Convert.ToString(o, CultureInfo.InvariantCulture),
    };

    private static string[] Recorded(BindingRig rig) =>
        rig.Fake.Calls.Select(c => c.Name + "(" + string.Join("|", c.Args.Select(Fmt)) + ")").ToArray();

    private static string[] Run(BindingRig rig, string source, bool lsl)
    {
        SchedulerScript s;
        try { s = rig.H.AddAndStart(source, lsl); }
        catch (SluaException e) { Assert.Fail("the script did not compile: " + e.Message); return null; }
        for (int i = 0; i < 20; i++)
        {
            rig.H.Pump();
            rig.H.Advance(2.1);
        }
        Assert.True(rig.H.FaultedScripts.IsEmpty, "the script faulted: " + string.Join("; ", rig.H.FaultedScripts.Select(f => f.FaultMessage)));
        Assert.Empty(rig.H.ReportedErrors);
        return Recorded(rig);
    }

    private static void Same(string[] expected, string[] actual) => Assert.Equal(string.Join("\n", expected), string.Join("\n", actual));

    private static string[] Lsl(BindingRig rig, string body)
    {
        OsBindings.ApplyHostList();
        return Run(rig, "default { state_entry() { " + body + " } }", lsl: true);
    }

    private const string Sha = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";

    [RequiresNativeFact]
    public void AnSLuaScriptCallsAnOsAnIwAndABotFunctionAndGetsTheirAnswers()
    {
        using var rig = new BindingRig();
        rig.Fake.Returns("osSHA256", Sha);
        rig.Fake.Returns("iwFormatTime", "noon");
        rig.Fake.Runs("botCreateBot", _ => { SyscallContext.Current?.SetResult("11111111-2222-3333-4444-555555555555", 0); return null; }); // a long-running call gives its value with SysReturn
        Same(new[]
        {
            "osSHA256(abc)", "iwFormatTime(0|1|%H)", "botCreateBot(A|B|Outfit|<1,2,3>|0)",
            "llOwnerSay(" + Sha + " noon 11111111-2222-3333-4444-555555555555)",
        }, Run(rig,
            "local h = ossl.SHA256('abc')\nlocal t = iw.FormatTime(0, 1, '%H')\nlocal b = bot.CreateBot('A', 'B', 'Outfit', vector(1, 2, 3), 0)\n"
            + "ll.OwnerSay(h .. ' ' .. t .. ' ' .. tostring(b))", lsl: false));
    }

    [RequiresNativeFact]
    public void AnLslScriptCallsTheSameFunctionsByTheirPlainNames()
    {
        using var rig = new BindingRig();
        rig.Fake.Returns("osSHA256", Sha);
        rig.Fake.Returns("iwFormatTime", "noon");
        rig.Fake.Runs("botCreateBot", _ => { SyscallContext.Current?.SetResult("11111111-2222-3333-4444-555555555555", 0); return null; }); // a long-running call gives its value with SysReturn
        Same(new[]
        {
            "osSHA256(abc)", "iwFormatTime(0|1|%H)", "botCreateBot(A|B|Outfit|<1,2,3>|0)",
            "llOwnerSay(" + Sha + " noon 11111111-2222-3333-4444-555555555555)",
        }, Lsl(rig,
            "string h = osSHA256(\"abc\"); string t = iwFormatTime(0, 1, \"%H\"); key b = botCreateBot(\"A\", \"B\", \"Outfit\", <1,2,3>, 0);"
            + " llOwnerSay(h + \" \" + t + \" \" + (string)b);"));
    }

    [RequiresNativeFact]
    public void AnSLuaScriptReachesEachSignatureOfAnOverloadedNameByItsArguments()
    {
        using var rig = new BindingRig();
        Same(new[]
        {
            "osNpcSay(npc|hi)", "osNpcSay(npc|5|hello)",
            "osMakeNotecard(card|text)", "osMakeNotecard(card|[a,b])",
            "osApproxEquals(1|2)", "osApproxEquals(<1,2,3>|<1,2,3>)", "osApproxEquals(1|2|0.5)",
        }, Run(rig,
            "ossl.NpcSay('npc', 'hi')\nossl.NpcSay('npc', 5, 'hello')\nossl.MakeNotecard('card', 'text')\nossl.MakeNotecard('card', {'a', 'b'})\n"
            + "ossl.ApproxEquals(1.0, 2.0)\nossl.ApproxEquals(vector(1, 2, 3), vector(1, 2, 3))\nossl.ApproxEquals(1.0, 2.0, 0.5)", lsl: false));
    }

    [RequiresNativeFact]
    public void AnLslScriptReachesEachSignatureOfAnOverloadedNameAsPhloxsCompilerPicksIt()
    {
        using var rig = new BindingRig();
        Same(new[]
        {
            "osNpcSay(npc|hi)", "osNpcSay(npc|5|hello)",
            "osMakeNotecard(card|text)", "osMakeNotecard(card|[a,b])",
            "osApproxEquals(1|2)", "osApproxEquals(<1,2,3>|<1,2,3>)",
        }, Lsl(rig,
            "osNpcSay(\"npc\", \"hi\"); osNpcSay(\"npc\", 5, \"hello\"); osMakeNotecard(\"card\", \"text\"); osMakeNotecard(\"card\", [\"a\", \"b\"]);"
            + " osApproxEquals(1.0, 2.0); osApproxEquals(<1,2,3>, <1,2,3>);"));
    }

    [RequiresNativeFact]
    public void AScriptSetsTheWeatherThroughIwSetWeather()
    {
        using var rig = new BindingRig();
        rig.Fake.Returns("iwSetWeather", 1);
        Same(new[] { "iwSetWeather(rain|0.5|2)", "llOwnerSay(1)" },
            Run(rig, "ll.OwnerSay(tostring(iw.SetWeather('rain', 0.5, 2)))", lsl: false));
    }

    [RequiresNativeFact]
    public void AnSLuaScriptUsesAWeatherABotAndAnIwConstantByName()
    {
        using var rig = new BindingRig();
        OsBindings.ApplyHostList();
        rig.Fake.Returns("iwSetWeather", 1);
        Same(new[] { "iwSetWeather(rain|0.5|1)", "llOwnerSay(true -3 11001)" },
            Run(rig, "local r = iw.SetWeather('rain', 0.5, WEATHER_SET)\nll.OwnerSay(tostring(r == WEATHER_SET) .. ' ' .. BOT_ERROR .. ' ' .. IW_PRIM_ALPHA)", lsl: false));
    }

    [RequiresNativeFact]
    public void AnLslScriptUsesAWeatherABotAndAnIwConstantByName()
    {
        using var rig = new BindingRig();
        rig.Fake.Returns("iwSetWeather", 1);
        Same(new[] { "iwSetWeather(rain|0.5|1)", "llOwnerSay(1 -3 11001)" },
            Lsl(rig, "integer r = iwSetWeather(\"rain\", 0.5, WEATHER_SET); llOwnerSay((string)(r == WEATHER_SET) + \" \" + (string)BOT_ERROR + \" \" + (string)IW_PRIM_ALPHA);"));
    }

    [RequiresNativeFact]
    public void AScriptReadsTheWeatherThroughIwGetWeather()
    {
        using var rig = new BindingRig();
        rig.Fake.Returns("iwGetWeather", new LSLList(new object[] { "rain", 0.5f, 3 }));
        Same(new[] { "iwGetWeather()", "llOwnerSay(3 rain)" },
            Run(rig, "local w = iw.GetWeather()\nll.OwnerSay(#w .. ' ' .. w[1])", lsl: false));
    }

    [RequiresNativeFact]
    public void AnSLuaCallNoSignatureTakesReportsAnErrorThatNamesTheFunction()
    {
        using var rig = new BindingRig();
        string[] calls = Run(rig, "local ok, err = pcall(ossl.TeleportAgent, 1)\nll.OwnerSay(tostring(ok) .. ' ' .. tostring(err))", lsl: false);
        string said = Assert.Single(calls);
        Assert.StartsWith("llOwnerSay(false ", said);
        Assert.Contains("osTeleportAgent", said);
    }
}
