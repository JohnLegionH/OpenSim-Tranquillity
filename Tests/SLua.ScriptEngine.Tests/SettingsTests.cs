/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System.Text.RegularExpressions;
using Nini.Config;
using Xunit;

namespace SLua.ScriptEngine.Tests;

/// <summary>The engine's settings in its [SLua] section, and their defaults when a key or the section is absent.</summary>
public class SettingsTests
{
    private static SLuaSettings Read(params (string Key, string Value)[] keys)
    {
        var source = new IniConfigSource();
        IConfig c = source.AddConfig(EngineIdentity.ConfigSection);
        foreach ((string key, string value) in keys)
            c.Set(key, value);
        return SLuaSettings.Read(source, new RecordingLog());
    }

    [Fact]
    public void WithNoSectionTheEngineIsOffAndNoLibraryPathIsSet()
    {
        SLuaSettings s = SLuaSettings.Read(new IniConfigSource(), new RecordingLog());
        Assert.False(s.Enabled);
        Assert.Null(s.NativeLibraryPath);
    }

    [Fact]
    public void AnEmptySectionLeavesTheEngineOff()
    {
        Assert.False(Read().Enabled);
    }

    [Fact]
    public void AnEmptyConfigSourceLeavesTheEngineOff()
    {
        Assert.False(SLuaSettings.Read(null, new RecordingLog()).Enabled);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void EnabledIsRead(string value, bool expected)
    {
        Assert.Equal(expected, Read(("Enabled", value)).Enabled);
    }

    [Fact]
    public void NativeLibraryPathIsRead()
    {
        Assert.Equal("/opt/slua", Read(("NativeLibraryPath", "/opt/slua")).NativeLibraryPath);
    }

    [Fact]
    public void ABlankNativeLibraryPathIsNotSet()
    {
        Assert.Null(Read(("NativeLibraryPath", "  ")).NativeLibraryPath);
    }

    [Fact]
    public void TheCompileCacheSettingsHaveTheirDefaultsAndAreRead()
    {
        SLuaSettings unset = Read();
        Assert.Equal("ScriptEngines", unset.ScriptEnginesPath);
        Assert.Equal(Path.Combine("ScriptEngines", "SLua"), unset.StateRoot);
        Assert.True(unset.CompileCache);
        Assert.Equal(256, unset.CompileCacheMaxMegabytes);

        SLuaSettings set = Read(("ScriptEnginesPath", "data/engines"), ("CompileCache", "false"), ("CompileCacheMaxMegabytes", "0"));
        Assert.Equal(Path.Combine("data/engines", "SLua"), set.StateRoot);
        Assert.False(set.CompileCache);
        Assert.Equal(0, set.CompileCacheMaxMegabytes);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("1048577")]
    [InlineData("lots")]
    public void ACacheSizeOutsideItsRangeIsWarnedOfAndTheDefaultUsed(string value)
    {
        var source = new IniConfigSource();
        source.AddConfig(EngineIdentity.ConfigSection).Set("CompileCacheMaxMegabytes", value);
        var log = new RecordingLog();

        Assert.Equal(256, SLuaSettings.Read(source, log).CompileCacheMaxMegabytes);
        Assert.Single(log.Warnings);
    }

    /// <summary>The keys of the [SLua] section of the shipped defaults, commented out or not, with the value written after each.</summary>
    private static Dictionary<string, string> ShippedSection()
    {
        string dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "Tranquillity.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);

        var keys = new Dictionary<string, string>();
        bool inSection = false;
        foreach (string raw in File.ReadAllLines(Path.Combine(dir, "Source", "OpenSim.Server.RegionServer", "AppData", "RegionServerDefaults.ini")))
        {
            string line = raw.Trim();
            if (line.StartsWith('['))
            {
                inSection = line == "[SLua]";
                continue;
            }
            if (!inSection)
                continue;
            Match m = Regex.Match(line, @"^;?\s*([A-Za-z]+)\s*=\s*(.*)$");
            if (m.Success)
                keys[m.Groups[1].Value] = m.Groups[2].Value.Trim().Trim('"');
        }
        return keys;
    }

    [Fact]
    public void TheShippedDefaultsListEveryKeyTheEngineReadsAndTheEngineIsOff()
    {
        Dictionary<string, string> shipped = ShippedSection();

        string[] read = typeof(SLuaSettings).GetProperties().Select(p => p.Name).Where(n => n != nameof(SLuaSettings.StateRoot)).ToArray();

        Assert.DoesNotContain(read, k => !shipped.ContainsKey(k));
        Assert.DoesNotContain(shipped.Keys, k => !read.Contains(k));
        Assert.Equal("false", shipped["Enabled"]);
    }

    [Fact]
    public void EveryValueTheShippedDefaultsWriteIsTheValueTheEngineUsesWhenTheKeyIsNotSet()
    {
        SLuaSettings shipped = Read(ShippedSection().Where(p => p.Value.Length > 0).Select(p => (p.Key, p.Value)).ToArray());
        SLuaSettings unset = Read();

        foreach (var property in typeof(SLuaSettings).GetProperties())
            Assert.Equal(property.GetValue(unset), property.GetValue(shipped));
    }
}
