/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using Nini.Config;
using Xunit;

namespace SLua.ScriptEngine.Tests;

/// <summary>The compile cache keeps no more than its bound on disk, removes the entries used longest ago first, and recompiles what it removed.</summary>
public class CompileCacheBoundTests
{
    private const string Stamp = "runtime=abc123 api=3 fns=0000";

    private static string SourceNumber(int n) => "default\n{\n    state_entry()\n    {\n        // " + n + "\n    }\n}\n";

    private sealed class Counter
    {
        public int Calls;
        public NativeCompile Native => (text, lsl) => { Interlocked.Increment(ref Calls); return new byte[] { 9, 8, 7, (byte)text.Length }; };
    }

    private static long BytesOnDisk(string folder) =>
        Directory.Exists(folder) ? new DirectoryInfo(folder).GetFiles("*.luc").Sum(f => f.Length) : 0;

    private static int FilesOnDisk(string folder) =>
        Directory.Exists(folder) ? new DirectoryInfo(folder).GetFiles("*.luc").Length : 0;

    /// <summary>The size of one entry, measured by putting one in an unbounded cache.</summary>
    private static long OneEntry()
    {
        using var dir = new TempFolder();
        using var compiler = new ScriptCompiler(null, new Counter().Native, null, new CompileCache(dir.Path, Stamp));
        compiler.Compile(SourceNumber(0));
        return BytesOnDisk(dir.Path);
    }

    [Fact]
    public void TheCacheNeverHoldsMoreThanItsBound()
    {
        long entry = OneEntry();
        long bound = entry * 3 + entry / 2;
        using var dir = new TempFolder();
        using var compiler = new ScriptCompiler(null, new Counter().Native, null, new CompileCache(dir.Path, Stamp, null, bound));

        for (int i = 0; i < 25; i++)
        {
            Assert.True(compiler.Compile(SourceNumber(i)).Success);
            Assert.True(BytesOnDisk(dir.Path) <= bound, "after " + (i + 1) + " sources the cache holds " + BytesOnDisk(dir.Path) + " bytes, bound " + bound);
        }

        Assert.Equal(3, FilesOnDisk(dir.Path));
    }

    [Fact]
    public void AnEvictedSourceRecompilesToTheSameAsset()
    {
        long entry = OneEntry();
        using var dir = new TempFolder();
        var counter = new Counter();
        using var compiler = new ScriptCompiler(null, counter.Native, null, new CompileCache(dir.Path, Stamp, null, entry * 2));
        CompileResult first = compiler.Compile(SourceNumber(1));
        compiler.Compile(SourceNumber(2));
        compiler.Compile(SourceNumber(3));   // pushes the first one out
        int callsBefore = counter.Calls;

        CompileResult again = compiler.Compile(SourceNumber(1));

        Assert.True(again.Success);
        Assert.False(again.FromCache);
        Assert.Equal(callsBefore + 1, counter.Calls);
        Assert.Equal(first.Asset, again.Asset);
    }

    [Fact]
    public void TheEntryUsedLongestAgoGoesFirst()
    {
        long entry = OneEntry();
        using var dir = new TempFolder();
        var counter = new Counter();
        using var compiler = new ScriptCompiler(null, counter.Native, null, new CompileCache(dir.Path, Stamp, null, entry * 2));
        compiler.Compile(SourceNumber(1));
        compiler.Compile(SourceNumber(2));
        Assert.True(compiler.Compile(SourceNumber(1)).FromCache);   // 1 is now newer than 2
        compiler.Compile(SourceNumber(3));                         // one has to go: 2
        int callsBefore = counter.Calls;

        CompileResult kept = compiler.Compile(SourceNumber(1));
        CompileResult gone = compiler.Compile(SourceNumber(2));

        Assert.True(kept.FromCache);
        Assert.False(gone.FromCache);
        Assert.Equal(callsBefore + 1, counter.Calls);
    }

    [Fact]
    public void EntriesAlreadyOnDiskCountAgainstTheBound()
    {
        long entry = OneEntry();
        using var dir = new TempFolder();
        using (var first = new ScriptCompiler(null, new Counter().Native, null, new CompileCache(dir.Path, Stamp)))
            for (int i = 0; i < 10; i++)
                first.Compile(SourceNumber(i));
        Assert.Equal(10, FilesOnDisk(dir.Path));

        using var compiler = new ScriptCompiler(null, new Counter().Native, null, new CompileCache(dir.Path, Stamp, null, entry * 4));
        compiler.Compile(SourceNumber(100));

        Assert.True(BytesOnDisk(dir.Path) <= entry * 4);
        Assert.Equal(4, FilesOnDisk(dir.Path));
    }

    [Fact]
    public void NoBoundKeepsEveryEntry()
    {
        using var dir = new TempFolder();
        using var compiler = new ScriptCompiler(null, new Counter().Native, null, new CompileCache(dir.Path, Stamp));

        for (int i = 0; i < 12; i++)
            compiler.Compile(SourceNumber(i));

        Assert.Equal(12, FilesOnDisk(dir.Path));
    }

    [Fact]
    public void TheBoundComesFromTheSettingInMegabytesAndDefaultsTo256()
    {
        var source = new IniConfigSource();
        IConfig config = source.AddConfig(EngineIdentity.ConfigSection);
        Assert.Equal(256, SLuaSettings.Read(source, null).CompileCacheMaxMegabytes);

        config.Set("CompileCacheMaxMegabytes", "32");
        Assert.Equal(32, SLuaSettings.Read(source, null).CompileCacheMaxMegabytes);

        config.Set("CompileCacheMaxMegabytes", "0");
        Assert.Equal(0, SLuaSettings.Read(source, null).CompileCacheMaxMegabytes);
    }
}
