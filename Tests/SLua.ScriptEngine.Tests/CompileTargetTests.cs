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
/// A viewer's compile target ("luau" or "lsl-luau"): the engine accepts it and compiles the script as the language it
/// names whatever the first line says (EngineInSceneTests covers the item that carries it).
/// </summary>
public class CompileTargetTests
{
    // ---- what the engine accepts ----

    private static SLuaEngine Engine(bool enabled = true, bool runtimeLoads = true)
    {
        var engine = new SLuaEngine(new RecordingLog(), (settings, log) => runtimeLoads);
        var source = new IniConfigSource();
        source.AddConfig(EngineIdentity.ConfigSection).Set("Enabled", enabled ? "true" : "false");
        engine.Initialise(source);
        return engine;
    }

    [Theory]
    [InlineData(ScriptCompileTarget.Luau)]
    [InlineData(ScriptCompileTarget.LslOnLuau)]
    public void AnEnabledEngineAcceptsBothLuauTargets(ScriptCompileTarget target)
    {
        Assert.True(Engine().AcceptsCompileTarget(target));
    }

    [Fact]
    public void NoTargetIsNotAnAcceptedTarget()
    {
        Assert.True(Engine().AcceptsCompileTarget(ScriptCompileTarget.Luau));
        Assert.False(Engine().AcceptsCompileTarget(ScriptCompileTarget.Unspecified));
    }

    [Theory]
    [InlineData(ScriptCompileTarget.Luau)]
    [InlineData(ScriptCompileTarget.LslOnLuau)]
    public void AnEngineThatIsOffOrWithoutItsRuntimeAcceptsNothing(ScriptCompileTarget target)
    {
        Assert.True(Engine().AcceptsCompileTarget(target));
        Assert.False(Engine(enabled: false).AcceptsCompileTarget(target));
        Assert.False(Engine(runtimeLoads: false).AcceptsCompileTarget(target));
    }

    // ---- the language the compiler uses ----

    private static (ScriptCompiler Compiler, List<(string Text, bool Lsl)> Calls) Compiler()
    {
        var calls = new List<(string Text, bool Lsl)>();
        var compiler = new ScriptCompiler(null, (text, lsl) => { calls.Add((text, lsl)); return new byte[] { 1 }; });
        return (compiler, calls);
    }

    [Theory]
    // the target decides the language, whatever the text or the first line says
    [InlineData("default { state_entry() {} }", ScriptCompileTarget.Luau, ScriptLanguage.Slua)]
    [InlineData("print(1)", ScriptCompileTarget.LslOnLuau, ScriptLanguage.Lsl)]
    [InlineData("--!slua\nprint(1)", ScriptCompileTarget.LslOnLuau, ScriptLanguage.Lsl)]
    [InlineData("//SLua:lsl\ndefault {}", ScriptCompileTarget.Luau, ScriptLanguage.Slua)]
    [InlineData("//SLua:slua\nprint(1)", ScriptCompileTarget.LslOnLuau, ScriptLanguage.Lsl)]
    [InlineData("//Phlox:\nprint(1)", ScriptCompileTarget.Luau, ScriptLanguage.Slua)]
    // no target: the first line, then the text, as before
    [InlineData("--!slua\nprint(1)", ScriptCompileTarget.Unspecified, ScriptLanguage.Slua)]
    [InlineData("print(1)", ScriptCompileTarget.Unspecified, ScriptLanguage.Lsl)]
    [InlineData("//SLua:slua\nprint(1)", ScriptCompileTarget.Unspecified, ScriptLanguage.Slua)]
    public void TheTargetDecidesTheLanguageTheScriptCompilesAs(string source, ScriptCompileTarget target, ScriptLanguage language)
    {
        var (compiler, calls) = Compiler();

        CompileResult result = compiler.Compile(source, target);

        Assert.True(result.Success, string.Join("; ", result.Errors?.Select(e => e.Message) ?? Array.Empty<string>()));
        Assert.Equal(language, result.Language);
        Assert.Equal(language == ScriptLanguage.Lsl, Assert.Single(calls).Lsl);
    }

    [Fact]
    public void AFirstLineThatNamesAnotherEngineIsBlankedWhenTheTargetMakesTheScriptLua()
    {
        var (compiler, calls) = Compiler();

        compiler.Compile("//Phlox:\nprint(1)", ScriptCompileTarget.Luau);

        string text = Assert.Single(calls).Text;
        Assert.StartsWith("\n", text);   // the line is gone, its newline kept so the error lines stay right
        Assert.DoesNotContain("Phlox", text);
    }
}
