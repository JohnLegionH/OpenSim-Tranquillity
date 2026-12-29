/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System.Runtime.CompilerServices;
using Nini.Config;
using OpenSim.Region.Framework.Interfaces;
using OpenSim.Region.Framework.Scenes;
using OpenSim.Tests.Common;
using SLua.ScriptEngine.Bindings;
using Xunit;

namespace SLua.ScriptEngine.Tests;

/// <summary>
/// A fact that needs the native library. The source tree holds it for win-x64 and linux-x64, and the build copies it
/// beside the tests; SLUA_SHIM_PATH names another one (a folder, or the file) and takes precedence. The fact is
/// skipped, with the reason, only on a platform the tree has no library for when SLUA_SHIM_PATH names none.
/// </summary>
public sealed class RequiresNativeFactAttribute : FactAttribute
{
    public RequiresNativeFactAttribute()
    {
        string path = Environment.GetEnvironmentVariable("SLUA_SHIM_PATH");
        bool named = !string.IsNullOrWhiteSpace(path)
            && (File.Exists(path) || File.Exists(Path.Combine(path, NativeRuntime.LibraryFileName)));
        if (!named && NativeRuntime.Rid != "win-x64" && NativeRuntime.Rid != "linux-x64")
            Skip = "the source tree has no SLua native library for " + NativeRuntime.Rid + "; set SLUA_SHIM_PATH";
    }
}

/// <summary>
/// A fact about the native library the build copies from the source tree to its output. The tree holds it for
/// win-x64 and linux-x64; on any other platform the fact is reported as skipped with the reason, not passed.
/// </summary>
public sealed class ShippedRuntimeFactAttribute : FactAttribute
{
    public ShippedRuntimeFactAttribute([CallerFilePath] string sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (NativeRuntime.Rid != "win-x64" && NativeRuntime.Rid != "linux-x64")
            Skip = "the source tree has no SLua native library for " + NativeRuntime.Rid;
    }
}

/// <summary>
/// The real library through the bindings. Loading it is process-wide state (the handle the bindings resolve to), so
/// these run one at a time, apart from the tests that replace the loader.
/// </summary>
[Collection("native-library")]
public class NativeLibraryTests
{
    private static void LoadRealLibrary()
    {
        RuntimeLoadResult r = NativeRuntime.Load(new NativeRuntimeOptions());
        Assert.True(r.Ok, r.Message);
    }

    [RequiresNativeFact]
    public void TheRealLibraryLoadsAndReportsApiVersionFive()
    {
        RuntimeLoadResult r = NativeRuntime.Load(new NativeRuntimeOptions());
        Assert.True(r.Ok, r.Message);
        Assert.Equal(5, r.ApiVersion);
        Assert.Equal(5, Host.ApiVersion());
        Assert.Contains("api=5", Host.Version());
        Assert.True(File.Exists(r.LibraryPath));
        // With no override, the file loaded is the one the build copied from the source tree.
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SLUA_SHIM_PATH")))
            Assert.Equal(Path.Combine(AppContext.BaseDirectory, "runtimes", NativeRuntime.Rid, "native", NativeRuntime.LibraryFileName), r.LibraryPath);
        TestContext.Current.TestOutputHelper?.WriteLine("loaded " + r.LibraryPath);
    }

    [RequiresNativeFact]
    public void ASluaScriptRunsThroughTheBindingsAndItsResultIsRead()
    {
        LoadRealLibrary();
        AllocStats before = Host.GetAllocStats();

        var reported = new List<Value>();
        using (var vm = new Vm(Watchdog.Resident))
        {
            vm.Register("ossl", "Report", (tag, args) => { reported.AddRange(args.ToArray()); return null; });
            byte[] asset = Host.Compile("ossl.Report(6 * 7)", lsl: false);
            using Script script = vm.NewScript(asset, tag: 1);
            script.Start();
            StepResult last = script.RunToIdle(0.05);
            Assert.NotEqual(StepStatus.Fault, last.Status);
        }

        Value result = Assert.Single(reported);
        Assert.Equal(42, result.Type == Bindings.ValueType.Number ? (long)result.N : result.I);

        AllocStats after = Host.GetAllocStats();
        Assert.Equal(before.LiveVms, after.LiveVms);
        Assert.Equal(before.LiveScripts, after.LiveScripts);
        Assert.Equal(before.LiveImages, after.LiveImages);
    }

    /// <summary>The loader as a region uses it, but without SLUA_SHIM_PATH, so the build output's copy is the one found.</summary>
    private static NativeRuntimeOptions ShippedOnly() => new NativeRuntimeOptions { GetEnvironmentVariable = _ => null };

    [ShippedRuntimeFact]
    public void TheBuildPutsTheLibraryInTheOutput()
    {
        string expected = Path.Combine(AppContext.BaseDirectory, "runtimes", NativeRuntime.Rid, "native", NativeRuntime.LibraryFileName);
        Assert.True(File.Exists(expected), expected);
    }

    [ShippedRuntimeFact]
    public void TheShippedLibraryLoadsAndReportsApiVersionFive()
    {
        RuntimeLoadResult r = NativeRuntime.Load(ShippedOnly());
        Assert.True(r.Ok, r.Message);
        Assert.Equal(5, r.ApiVersion);
        Assert.Equal(5, Host.ApiVersion());
        Assert.Contains("api=5", Host.Version());
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "runtimes", NativeRuntime.Rid, "native", NativeRuntime.LibraryFileName), r.LibraryPath);
    }

    [ShippedRuntimeFact]
    public void LoadingNamesTheEngineToTheLibrary()
    {
        RuntimeLoadResult r = NativeRuntime.Load(ShippedOnly());
        Assert.True(r.Ok, r.Message);
        Assert.Equal("SLua", Host.EngineName);
    }

    [ShippedRuntimeFact]
    public void SwitchedOnInARegionTheEngineLoadsTheLibraryAndRegisters()
    {
        var log = new RecordingLog();
        var engine = new SLuaEngine(log, (settings, l) => NativeRuntime.Gate(ShippedOnly(), l));
        var source = new IniConfigSource();
        source.AddConfig(EngineIdentity.ConfigSection).Set("Enabled", "true");
        Scene scene = new SceneHelpers().SetupScene();
        // The region's world communication module: an engine in a region without one disables itself.
        scene.RegisterModuleInterface<IWorldComm>(new ChatAndListenTests.StandInWorldComm());
        engine.Initialise(source);
        engine.AddRegion(scene);
        engine.RegionLoaded(scene);

        Assert.Same(engine, Assert.Single(scene.RequestModuleInterfaces<IScriptModule>()));
        Assert.Empty(log.Errors);
        Assert.Contains(log.Lines, l => l.StartsWith("INFO Native runtime ") && l.Contains("API version 5"));
    }
}
