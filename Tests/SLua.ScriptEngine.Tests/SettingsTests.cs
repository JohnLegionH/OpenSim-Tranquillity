/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System.Threading;
using System.Text.RegularExpressions;
using Nini.Config;
using Xunit;

namespace SLua.ScriptEngine.Tests;

/// <summary>The section's keys and their defaults.</summary>
public class SettingsTests
{
    private static SLuaSettings Read(Action<IConfig> fill, out RecordingLog log, Action<IConfigSource> other = null)
    {
        var source = new IniConfigSource();
        IConfig c = source.AddConfig(EngineIdentity.ConfigSection);
        fill?.Invoke(c);
        other?.Invoke(source);
        log = new RecordingLog();
        return SLuaSettings.Read(source, log);
    }

    [Fact]
    public void DefaultsAreTheDocumentedOnes()
    {
        SLuaSettings s = Read(null, out RecordingLog log);
        Assert.False(s.Enabled);
        Assert.Equal("ScriptEngines", s.ScriptEnginesPath);
        Assert.Equal(1, s.WorkerThreads);
        Assert.Equal(ThreadPriority.Lowest, s.SchedulerThreadPriority);
        Assert.Equal(2.0, s.QuantaMs);
        Assert.Equal("default", s.Watchdog);
        Assert.Equal(128, s.MemoryLimitKiB);
        Assert.Equal(0.1, s.MinTimerInterval, 6);
        Assert.Equal(64, s.MaxEventQueue);
        Assert.Equal(2500, s.StateSaveIntervalMs);
        Assert.True(s.CompileCache);
        Assert.Equal("auto", s.ServiceCallDeferral);
        Assert.Equal(4, s.ServiceCallThreads);
        Assert.Equal(35000, s.ServiceCallTimeoutMs);
        Assert.True(s.ResetThrottle && s.ChatThrottle && s.BotThrottle && s.PhysicsThrottle && s.LinkMessageThrottle
            && s.NotecardThrottle && s.NotecardCache && s.FormatStringThrottle && s.HttpInFlightThrottle);
        Assert.Equal("sl", s.NotecardPause);
        Assert.False(s.AllowGodFunctions);
        Assert.Null(s.NativeLibraryPath);
        Assert.Empty(log.Lines);
    }

    [Fact]
    public void ConfiguredValuesAreRead()
    {
        SLuaSettings s = Read(c =>
        {
            c.Set("Enabled", "true");
            c.Set("ScriptEnginesPath", "/srv/engines");
            c.Set("WorkerThreads", "3");
            c.Set("SchedulerThreadPriority", "Normal");
            c.Set("QuantaMs", "4");
            c.Set("Watchdog", "threaded");
            c.Set("MemoryLimitKiB", "64");
            c.Set("NativeLibraryPath", "/opt/slua");
            c.Set("ChatThrottle", "false");
        }, out RecordingLog log);
        Assert.True(s.Enabled);
        Assert.Equal("/srv/engines", s.ScriptEnginesPath);
        Assert.Equal(3, s.WorkerThreads);
        Assert.Equal(ThreadPriority.Normal, s.SchedulerThreadPriority);
        Assert.Equal(4.0, s.QuantaMs);
        Assert.Equal("threaded", s.Watchdog);
        Assert.Equal(64, s.MemoryLimitKiB);
        Assert.Equal("/opt/slua", s.NativeLibraryPath);
        Assert.False(s.ChatThrottle);
        Assert.Empty(log.Lines);
    }

    [Fact]
    public void AMemoryLimitAboveTheCeilingIsLoggedAndReplacedByTheCeiling()
    {
        SLuaSettings s = Read(c => c.Set("MemoryLimitKiB", "512"), out RecordingLog log);
        Assert.Equal(128, s.MemoryLimitKiB);
        Assert.Single(log.Warnings);
    }

    [Fact]
    public void ANameThatIsNotAWatchdogModeIsLoggedAndTheDefaultUsed()
    {
        SLuaSettings s = Read(c => c.Set("Watchdog", "signal"), out RecordingLog log);
        Assert.Equal("default", s.Watchdog);
        Assert.Single(log.Warnings);
    }

    [Fact]
    public void WorkerThreadsBelowOneBecomeOne()
    {
        Assert.Equal(1, Read(c => c.Set("WorkerThreads", "0"), out _).WorkerThreads);
    }

    [Fact]
    public void GodFunctionsFallBackToYEnginesSettingAndTheEnginesOwnWins()
    {
        Assert.True(Read(null, out _, src => src.AddConfig("YEngine").Set("AllowGodFunctions", "true")).AllowGodFunctions);
        Assert.False(Read(c => c.Set("AllowGodFunctions", "false"), out _, src => src.AddConfig("YEngine").Set("AllowGodFunctions", "true")).AllowGodFunctions);
    }

    [Fact]
    public void ScriptEnginesPathGainsTheEnginesOwnFolder()
    {
        Assert.Equal(Path.Combine("ScriptEngines", "SLua"), Read(null, out _).StateRoot);
        Assert.Equal(Path.Combine("/srv/engines", "SLua"), Read(c => c.Set("ScriptEnginesPath", "/srv/engines"), out _).StateRoot);
    }

    [Theory]
    [InlineData("WorkerThreads", "0", 1)]
    [InlineData("WorkerThreads", "65", 1)]
    [InlineData("WorkerThreads", "many", 1)]
    [InlineData("MaxEventQueue", "0", 64)]
    [InlineData("StateSaveIntervalMs", "1", 2500)]
    [InlineData("StateSaveIntervalMs", "99", 2500)]
    [InlineData("ServiceCallThreads", "100000", 4)]
    [InlineData("ServiceCallTimeoutMs", "-5", 35000)]
    [InlineData("KillAfterPunishments", "-1", 20)]
    [InlineData("KillAfterPunishments", "100001", 20)]
    [InlineData("StateLoadRetries", "1000", 3)]
    [InlineData("StateLoadRetryDelayMs", "abc", 500)]
    [InlineData("CompileCacheMaxMegabytes", "-1", 256)]
    [InlineData("MemoryLimitKiB", "0", 128)]
    public void AWholeNumberOutsideItsRangeIsLoggedOnceAndTheDefaultUsed(string key, string value, int expected)
    {
        SLuaSettings s = Read(c => c.Set(key, value), out RecordingLog log);

        Assert.Equal(expected, (int)typeof(SLuaSettings).GetProperty(key).GetValue(s));
        Assert.Single(log.Warnings);
        Assert.Contains(key, log.Warnings.Single());
    }

    [Theory]
    [InlineData("QuantaMs", "0", 2.0)]
    [InlineData("QuantaMs", "5000", 2.0)]
    [InlineData("QuantaMs", "fast", 2.0)]
    [InlineData("MinTimerInterval", "-1", 0.1)]
    [InlineData("MinTimerInterval", "100000", 0.1)]
    [InlineData("ErrorQuietSeconds", "0", 10.0)]
    public void ANumberOutsideItsRangeIsLoggedOnceAndTheDefaultUsed(string key, string value, double expected)
    {
        SLuaSettings s = Read(c => c.Set(key, value), out RecordingLog log);

        Assert.Equal(expected, (double)typeof(SLuaSettings).GetProperty(key).GetValue(s), 6);
        Assert.Single(log.Warnings);
    }

    [Theory]
    [InlineData("StateLoadRetries", "0", 0)]
    [InlineData("CompileCacheMaxMegabytes", "0", 0)]
    [InlineData("StateSaveIntervalMs", "100", 100)]
    [InlineData("WorkerThreads", "64", 64)]
    public void AValueAtTheEdgeOfItsRangeIsKeptWithoutAWarning(string key, string value, int expected)
    {
        SLuaSettings s = Read(c => c.Set(key, value), out RecordingLog log);

        Assert.Equal(expected, (int)typeof(SLuaSettings).GetProperty(key).GetValue(s));
        Assert.Empty(log.Lines);
    }

    private static string ShippedDefaults()
    {
        for (string dir = AppContext.BaseDirectory; dir != null; dir = Path.GetDirectoryName(dir))
        {
            string path = Path.Combine(dir, "Source", "OpenSim.Server.RegionServer", "AppData", "RegionServerDefaults.ini");
            if (File.Exists(path))
                return path;
        }
        throw new FileNotFoundException("RegionServerDefaults.ini was not found above the test folder");
    }

    /// <summary>The keys of the [SLua] section of the shipped defaults, commented out or not, with the value written after each.</summary>
    private static Dictionary<string, string> ShippedSection()
    {
        var keys = new Dictionary<string, string>();
        bool inSection = false;
        foreach (string raw in File.ReadAllLines(ShippedDefaults()))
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

        Assert.Empty(read.Where(k => !shipped.ContainsKey(k)));
        Assert.Empty(shipped.Keys.Where(k => !read.Contains(k)));
        Assert.Equal("false", shipped["Enabled"]);
    }

    [Fact]
    public void EveryValueTheShippedDefaultsWriteIsTheValueTheEngineUsesWhenTheKeyIsNotSet()
    {
        Dictionary<string, string> shipped = ShippedSection();

        SLuaSettings s = Read(c => { foreach (var pair in shipped) if (pair.Value.Length > 0) c.Set(pair.Key, pair.Value); }, out RecordingLog log);
        SLuaSettings unset = Read(null, out _);

        Assert.Empty(log.Lines);
        foreach (var property in typeof(SLuaSettings).GetProperties().Where(p => p.Name != nameof(SLuaSettings.StateRoot)))
            Assert.Equal(property.GetValue(unset), property.GetValue(s));
    }

    [Fact]
    public void AnEmptyConfigSourceLeavesTheEngineOff()
    {
        Assert.False(SLuaSettings.Read(null, new RecordingLog()).Enabled);
    }

    [Fact]
    public void ABlankNativeLibraryPathIsNotSet()
    {
        Assert.Null(Read(c => c.Set("NativeLibraryPath", "  "), out _).NativeLibraryPath);
    }
}
