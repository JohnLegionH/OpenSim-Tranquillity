/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using SLua.ScriptEngine.Bindings;
using OpenMetaverse;
using Xunit;

namespace SLua.ScriptEngine.Tests;

/// <summary>The asset service stand-in: serves text by asset id and records what was asked for.</summary>
internal sealed class FakeAssets : IScriptTextSource
{
    private readonly Dictionary<UUID, string> m_text = new();
    public readonly List<UUID> Asked = new();

    public FakeAssets With(UUID id, string text) { m_text[id] = text; return this; }

    public void Fetch(UUID assetId, Action<string> done)
    {
        lock (Asked) Asked.Add(assetId);
        done(m_text.TryGetValue(assetId, out string t) ? t : null);
    }
}

/// <summary>
/// The loader with the real library: text in, a compile outcome out, with the editor's
/// errors published for the load. The library's counters are process-wide, so these run one at a time.
/// </summary>
[Collection("native-library")]
public class ScriptLoaderTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private const string GoodSlua = "--!slua\nll.Say(0, 'hello')\n";
    private const string GoodLsl = "default\n{\n    state_entry()\n    {\n        llSay(0, \"hello\");\n    }\n}\n";

    private sealed class Rig : IDisposable
    {
        public readonly RecordingLog Log = new();
        public readonly ScriptCompiler Compiler;
        public readonly ScriptLoader Loader;

        public Rig(NativeCompile native = null, IScriptTextSource assets = null, CompileCache cache = null)
        {
            RealLibrary.Load();
            Compiler = new ScriptCompiler(null, native ?? Host.Compile, Log, cache);
            Loader = new ScriptLoader(Compiler, assets ?? new FakeAssets(), Log);
        }

        public List<string> Load(UUID item, string source, UUID? asset = null)
        {
            Loader.Post(new LoadRequest { ItemID = item, AssetID = asset ?? UUID.Random(), Source = source });
            return Loader.WaitForCompileErrors(item, Wait);
        }

        public void Dispose()
        {
            Loader.Dispose();
            Compiler.Dispose();
        }
    }

    [RequiresNativeFact]
    public void AnOwnedSluaScriptIsCompiled()
    {
        using var rig = new Rig();
        UUID item = UUID.Random();
        Assert.Empty(rig.Load(item, GoodSlua));
        Assert.True(rig.Loader.IsCompiled(item));
    }

    [RequiresNativeFact]
    public void AnOwnedLslScriptIsCompiled()
    {
        using var rig = new Rig();
        UUID item = UUID.Random();
        Assert.Empty(rig.Load(item, GoodLsl));
        Assert.True(rig.Loader.IsCompiled(item));
        Assert.DoesNotContain(rig.Log.Lines, l => l.Contains(item.ToString())); // no line per compiled script
    }

    [RequiresNativeFact]
    public void AScriptWithNoTextIsFetchedFromTheAssetServiceByItsAssetId()
    {
        UUID asset = UUID.Random(), item = UUID.Random();
        var assets = new FakeAssets().With(asset, GoodSlua);
        using var rig = new Rig(assets: assets);
        Assert.Empty(rig.Load(item, "", asset));
        Assert.Equal(new[] { asset }, assets.Asked);
        Assert.True(rig.Loader.IsCompiled(item));
    }

    [RequiresNativeFact]
    public void AnAssetThatIsMissingOrNotScriptTextIsAnErrorForTheEditor()
    {
        using var rig = new Rig();
        UUID item = UUID.Random();
        List<string> errors = rig.Load(item, "", UUID.Random());
        string error = Assert.Single(errors);
        Assert.Contains("not script text", error);
        Assert.False(rig.Loader.IsCompiled(item));
    }

    [RequiresNativeFact]
    public void ACompileErrorReachesTheEditorAndLeavesNothingCompiled()
    {
        using var rig = new Rig();
        UUID item = UUID.Random();
        List<string> errors = rig.Load(item, "--!slua\nlocal a = 1\nlocal b = = 2\n");
        string error = Assert.Single(errors);
        Assert.StartsWith("(3,0) Error: ", error);
        Assert.False(rig.Loader.IsCompiled(item));
    }

    [RequiresNativeFact]
    public void TheRefusalOfAnOsFunctionInLslReachesTheEditor()
    {
        using var rig = new Rig(); // loads the library, which gives it the list
        UUID item = UUID.Random();
        List<string> errors = rig.Load(item, "default\n{\n    state_entry()\n    {\n        osGetGridName();\n    }\n}\n");
        Assert.Contains("osGetGridName", Assert.Single(errors));
        Assert.Contains("Phlox", errors[0]);
    }

    [RequiresNativeFact]
    public void PostingReturnsAtOnceAndTheCompileRunsOnItsOwnThreads()
    {
        using var gate = new ManualResetEventSlim();
        string compileThread = null;
        int compileThreadId = 0;
        using var rig = new Rig(native: (text, lsl) =>
        {
            compileThread = Thread.CurrentThread.Name;
            compileThreadId = Environment.CurrentManagedThreadId;
            gate.Wait(Wait);
            return Host.Compile(text, lsl);
        });
        UUID item = UUID.Random();

        long serial = rig.Loader.Post(new LoadRequest { ItemID = item, AssetID = UUID.Random(), Source = GoodSlua });

        // The native compile is still held, and the caller has its answer: it did not wait for the compile.
        Assert.True(serial > 0);
        Assert.False(rig.Loader.IsCompiled(item));
        gate.Set();
        Assert.Empty(rig.Loader.WaitForCompileErrors(item, Wait));
        Assert.NotEqual(Environment.CurrentManagedThreadId, compileThreadId);
        Assert.Contains("compile", compileThread);
    }

    [RequiresNativeFact]
    public void ManyItemsMadeFromOneAssetCompileOnce()
    {
        using var dir = new TempFolder();
        int natives = 0;
        using var rig = new Rig(native: (t, l) => { Interlocked.Increment(ref natives); return Host.Compile(t, l); },
                                cache: new CompileCache(dir.Path, "runtime=test api=3 fns=none"));
        var items = Enumerable.Range(0, 10).Select(_ => UUID.Random()).ToList();

        foreach (UUID item in items)
            Assert.Empty(rig.Load(item, GoodSlua));

        Assert.All(items, item => Assert.True(rig.Loader.IsCompiled(item)));
        Assert.Equal(1, natives);
    }

    [RequiresNativeFact]
    public void ANewerSaveOfAnItemReplacesTheOlderAndTheEditorIsAnsweredForIt()
    {
        using var gate = new ManualResetEventSlim();
        using var rig = new Rig(native: (t, l) => { gate.Wait(Wait); return Host.Compile(t, l); });
        UUID item = UUID.Random(), first = UUID.Random(), second = UUID.Random();

        rig.Loader.Post(new LoadRequest { ItemID = item, AssetID = first, Source = "--!slua\nlocal b = = 2" });
        rig.Loader.Post(new LoadRequest { ItemID = item, AssetID = second, Source = "--!slua\nll.Say(0, 'two')" });
        gate.Set();

        Assert.Empty(rig.Loader.WaitForCompileErrors(item, Wait)); // the answer for the save this thread posted last
        Assert.True(rig.Loader.IsCompiled(item));
    }

    [RequiresNativeFact]
    public void AWaitingEditorGetsTheTimeoutTextWhenTheCompileTakesTooLong()
    {
        using var gate = new ManualResetEventSlim();
        using var rig = new Rig(native: (t, l) => { gate.Wait(Wait); return Host.Compile(t, l); });
        UUID item = UUID.Random();
        rig.Loader.Post(new LoadRequest { ItemID = item, AssetID = UUID.Random(), Source = GoodSlua });

        List<string> answer = rig.Loader.WaitForCompileErrors(item, TimeSpan.FromMilliseconds(200));

        Assert.Equal(new[] { ScriptLoader.ErrorWaitTimedOut }, answer);
        gate.Set();
    }

    [RequiresNativeFact]
    public void AnItemTheLoaderNeverSawGetsNullSoTheOwningEngineAnswers()
    {
        using var rig = new Rig();
        Assert.Null(rig.Loader.WaitForCompileErrors(UUID.Random(), TimeSpan.FromSeconds(1)));
    }

    [RequiresNativeFact]
    public void DisownedWhileAnEditorWaitsTheEditorGetsNullAndNothingIsHeld()
    {
        using var gate = new ManualResetEventSlim();
        using var rig = new Rig(native: (t, l) => { gate.Wait(Wait); return Host.Compile(t, l); });
        UUID item = UUID.Random();
        rig.Loader.Post(new LoadRequest { ItemID = item, AssetID = UUID.Random(), Source = GoodSlua });
        List<string> answer = new();
        bool returned = false;
        var waiter = new Thread(() => { answer = rig.Loader.WaitForCompileErrors(item, Wait); returned = true; });
        waiter.Start();
        Thread.Sleep(100);

        rig.Loader.Disown(item);

        Assert.True(waiter.Join(TimeSpan.FromSeconds(10)));
        Assert.True(returned);
        Assert.Null(answer);
        gate.Set();
        Thread.Sleep(100);
        Assert.False(rig.Loader.IsCompiled(item));
        Assert.Null(rig.Loader.WaitForCompileErrors(item, TimeSpan.FromMilliseconds(100)));
    }

    [RequiresNativeFact]
    public void DisowningACompiledScriptForgetsIt()
    {
        using var rig = new Rig();
        UUID item = UUID.Random();
        Assert.Empty(rig.Load(item, GoodSlua));

        rig.Loader.Disown(item);

        Assert.False(rig.Loader.IsCompiled(item));
    }

    [RequiresNativeFact]
    public void HostileSourceIsAnEditorErrorAndTheLoaderGoesOnToLoadTheNextScript()
    {
        using var rig = new Rig();
        UUID bad = UUID.Random(), good = UUID.Random();

        string deep = "default\n{\n    state_entry()\n    {\n        integer x = " + new string('(', 5000) + "1" + new string(')', 5000) + ";\n    }\n}\n";
        List<string> errors = rig.Load(bad, deep);
        Assert.Contains("nested too deeply", Assert.Single(errors));
        Assert.False(rig.Loader.IsCompiled(bad));

        Assert.Empty(rig.Load(good, GoodSlua));
        Assert.True(rig.Loader.IsCompiled(good));
    }

    [RequiresNativeFact]
    public void ACompilerThatFailsUnexpectedlyIsAnErrorForThatScriptOnly()
    {
        using var rig = new Rig(native: (t, l) => t.Contains("explode") ? throw new InvalidOperationException("boom") : Host.Compile(t, l));
        UUID bad = UUID.Random(), good = UUID.Random();

        string error = Assert.Single(rig.Load(bad, "--!slua\n-- explode\n"));
        Assert.Contains("not a script error", error);
        Assert.False(rig.Loader.IsCompiled(bad));
        Assert.Empty(rig.Load(good, GoodSlua));
    }

    private static bool IsSummary(string line) => line.StartsWith("INFO Scripts loaded: ");

    private static void Until(Func<bool> done)
    {
        Assert.True(SpinWait.SpinUntil(done, Wait), "not reached in time");
    }

    [Fact]
    public void TwoHundredLoadsGiveOneSummaryLineAndALaterSingleSaveGivesNone()
    {
        using var dir = new TempFolder();
        using var gate = new ManualResetEventSlim();
        var log = new RecordingLog();
        using var compiler = new ScriptCompiler(null, (text, lsl) =>
        {
            gate.Wait(Wait);
            return text.Contains("explode") ? throw new InvalidOperationException("boom") : new byte[] { 1 };
        }, log, new CompileCache(dir.Path, "runtime=test api=5 fns=none"));
        using var loader = new ScriptLoader(compiler, new FakeAssets(), log) { BatchQuiet = TimeSpan.FromMilliseconds(100) };
        var items = Enumerable.Range(0, 200).Select(_ => UUID.Random()).ToList();

        // 10 that fail, 100 with one text (compiled once, then from the cache) and 90 of their own.
        for (int i = 0; i < items.Count; i++)
        {
            string source = i < 10 ? $"--!slua\n-- explode {i}\n" : i < 110 ? "--!slua\n-- same\n" : $"--!slua\n-- own {i}\n";
            loader.Post(new LoadRequest { ItemID = items[i], AssetID = UUID.Random(), Source = source });
        }
        gate.Set();

        Until(() => log.Lines.Any(IsSummary));
        Assert.Equal("INFO Scripts loaded: 190 compiled (99 of them from the compile cache), 10 failed", Assert.Single(log.Lines, IsSummary));
        Assert.DoesNotContain(log.Lines, l => l.StartsWith("INFO ") && items.Any(item => l.Contains(item.ToString())));

        UUID later = UUID.Random();
        loader.Post(new LoadRequest { ItemID = later, AssetID = UUID.Random(), Source = "--!slua\n-- later\n" });
        Assert.Empty(loader.WaitForCompileErrors(later, Wait));
        Thread.Sleep(500); // several quiet periods: proves that no second line comes

        Assert.Single(log.Lines, IsSummary);
    }

    [Fact]
    public void ASaveAnEditorWaitsForIsNotHeldBehindTheLoadsQueuedBeforeIt()
    {
        using var first = new ManualResetEventSlim();
        using var rest = new ManualResetEventSlim();
        var log = new RecordingLog();
        using var compiler = new ScriptCompiler(null, (text, lsl) =>
        {
            if (text.Contains("first")) first.Wait(Wait);
            else if (text.Contains("queued")) rest.Wait(Wait);
            return new byte[] { 1 };
        }, log);
        using var loader = new ScriptLoader(compiler, new FakeAssets(), log);
        void Queue(string source) => loader.Post(new LoadRequest { ItemID = UUID.Random(), AssetID = UUID.Random(), Source = source });
        Queue("--!slua\n-- first\n");
        for (int i = 0; i < 20; i++)
            Queue($"--!slua\n-- queued {i}\n");

        List<string> answer = null;
        var editor = new Thread(() =>
        {
            UUID saved = UUID.Random();
            loader.Post(new LoadRequest { ItemID = saved, AssetID = UUID.Random(), Source = "--!slua\n-- saved\n" });
            answer = loader.WaitForCompileErrors(saved, TimeSpan.FromSeconds(5));
        });
        editor.Start();
        Until(() => editor.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin));
        first.Set(); // the compile under way ends; every queued one would now be held

        Assert.True(editor.Join(Wait));
        rest.Set();
        Assert.Empty(answer);
    }
}
