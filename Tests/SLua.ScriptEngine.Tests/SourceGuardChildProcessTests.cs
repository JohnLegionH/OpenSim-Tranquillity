/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System.Diagnostics;
using System.Text;
using Xunit;

namespace SLua.ScriptEngine.Tests;

/// <summary>
/// Hostile LSL shapes the pre-check does not count (nested if and else-if with no braces) compiled with the real compiler in a
/// child process, so a native stack overflow or a hang ends only the child. The parent test starts a copy of this test program
/// that runs <see cref="ProbeChild"/> alone, and reads what the child wrote.
/// </summary>
[Collection("native-library")]
public class SourceGuardChildProcessTests
{
    private const string ShapeVariable = "SLUA_GUARD_PROBE_SHAPE";
    private const string ResultVariable = "SLUA_GUARD_PROBE_RESULT";

    /// <summary>The source for a shape, built to be a little under the size limit.</summary>
    internal static string Shape(string name, int depth)
    {
        var body = new StringBuilder();
        switch (name)
        {
            case "nested-if":
                for (int i = 0; i < depth; i++)
                    body.Append("if(1)");
                body.Append(';');
                break;
            case "else-if-chain":
                body.Append("if(1);");
                for (int i = 0; i < depth; i++)
                    body.Append("else if(1);");
                break;
            default:
                throw new ArgumentException(name);
        }
        return "default\n{\n    state_entry()\n    {\n" + body + "\n    }\n}\n";
    }

    /// <summary>Run by the child process only: compiles the shape named in the environment and writes how it ended.</summary>
    [Fact]
    public void ProbeChild()
    {
        string shape = Environment.GetEnvironmentVariable(ShapeVariable);
        string result = Environment.GetEnvironmentVariable(ResultVariable);
        if (string.IsNullOrEmpty(shape) || string.IsNullOrEmpty(result))
            return; // an ordinary run of the suite: nothing to probe
        string[] parts = shape.Split(':');
        RealLibrary.Load();
        using var compiler = new ScriptCompiler();
        CompileResult r = compiler.Compile(Shape(parts[0], int.Parse(parts[1])));
        File.WriteAllText(result, r.Success ? "compiled" : "refused: " + r.Errors.FirstOrDefault().Message);
    }

    [RequiresNativeTheory]
    [InlineData("nested-if", 49000)]
    [InlineData("nested-if", 5000)]
    [InlineData("else-if-chain", 21000)]
    [InlineData("else-if-chain", 2000)]
    public void BracelessNestingEndsAsACompileResultAndNeverAHangOrACrash(string shape, int depth)
    {
        using var dir = new TempFolder();
        string result = Path.Combine(dir.Path, "result.txt");
        string testProgram = typeof(SourceGuardChildProcessTests).Assembly.Location;
        var psi = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("exec");
        psi.ArgumentList.Add(testProgram);
        psi.ArgumentList.Add("-method");
        psi.ArgumentList.Add(typeof(SourceGuardChildProcessTests).FullName + "." + nameof(ProbeChild));
        psi.Environment[ShapeVariable] = shape + ":" + depth;
        psi.Environment[ResultVariable] = result;

        using Process child = Process.Start(psi)!;
        Task<string> output = child.StandardOutput.ReadToEndAsync();
        Task<string> errors = child.StandardError.ReadToEndAsync();
        bool exited = child.WaitForExit(180_000);
        if (!exited)
            child.Kill(entireProcessTree: true); // the probe's own child, started above
        child.WaitForExit();

        Assert.True(exited, $"{shape} at {depth} did not finish in 180 s");
        Assert.True(child.ExitCode == 0 && File.Exists(result), $"{shape} at {depth} ended the child process: exit code {child.ExitCode}\n{output.Result}\n{errors.Result}");
        string ended = File.ReadAllText(result);
        Assert.True(ended == "compiled" || ended.StartsWith("refused: "), ended);
    }
}
