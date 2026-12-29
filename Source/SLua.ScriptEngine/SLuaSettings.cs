/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System;
using System.Globalization;
using System.IO;
using System.Threading;
using Nini.Config;

namespace SLua.ScriptEngine
{
    /// <summary>
    /// The settings in the engine's configuration section. The shipped defaults carry the section with Enabled = false,
    /// so a stock install does not load the engine, and list every key below with its default. A value that is not a
    /// number, or is outside the range the key allows, is logged once and the default is used. Every default is the value
    /// used when the key is not set; none of them changes how another engine behaves.
    /// </summary>
    internal sealed class SLuaSettings
    {
        /// <summary>The ceiling for a script's memory limit, in KiB. A larger configured value is replaced by it.</summary>
        public const int MemoryLimitCeilingKiB = 128;

        private static readonly string[] WatchdogModes = { "default", "resident", "threaded" };
        private static readonly string[] DeferralModes = { "auto", "always", "never" };
        private static readonly string[] NotecardPauses = { "sl", "halcyon" };

        /// <summary>Loads the engine in the region.</summary>
        public bool Enabled { get; private set; }

        /// <summary>The base folder; the engine appends its own name to get <see cref="StateRoot"/>.</summary>
        public string ScriptEnginesPath { get; private set; } = "ScriptEngines";

        /// <summary>Worker threads per region, each with its own VM.</summary>
        public int WorkerThreads { get; private set; } = 1;

        public ThreadPriority SchedulerThreadPriority { get; private set; } = ThreadPriority.Lowest;

        /// <summary>Run window per script step, in milliseconds.</summary>
        public double QuantaMs { get; private set; } = 2.0;

        /// <summary>"default", "resident" or "threaded".</summary>
        public string Watchdog { get; private set; } = "default";

        /// <summary>Per-script memory limit in KiB; never above <see cref="MemoryLimitCeilingKiB"/>.</summary>
        public int MemoryLimitKiB { get; private set; } = MemoryLimitCeilingKiB;

        /// <summary>Floor for llSetTimerEvent in seconds; same key and default as the other engines.</summary>
        public double MinTimerInterval { get; private set; } = 0.1;

        public int MaxEventQueue { get; private set; } = 64;

        /// <summary>A script with no engine header and no saved state is taken by this engine as LSL (ClaimHeaderlessScripts).</summary>
        public bool ClaimHeaderlessScripts { get; private set; }

        /// <summary>An event that wakes an idle script puts it at the front of its worker's ring (once per ring cycle).</summary>
        public bool EventFrontOfRing { get; private set; } = true;

        /// <summary>Consecutive punished turns after which a script is killed.</summary>
        public int KillAfterPunishments { get; private set; } = 20;
        public int StateSaveIntervalMs { get; private set; } = 2500;

        /// <summary>Whether the engine keeps its scripts' state across a restart (SaveScriptState). Off, a restart starts every script fresh and no database is made.</summary>
        public bool SaveScriptState { get; private set; } = true;

        /// <summary>A script that repeats the same error message is told to its owner once, then as a count after a quiet interval (ErrorRateLimit).</summary>
        public bool ErrorRateLimit { get; private set; } = true;

        /// <summary>How long a script must stop repeating an error before the count of the repeats is told, in seconds (ErrorQuietSeconds).</summary>
        public double ErrorQuietSeconds { get; private set; } = 10.0;

        /// <summary>How many times a failed read of a script's saved state is tried again before the script is held (StateLoadRetries).</summary>
        public int StateLoadRetries { get; private set; } = 3;

        /// <summary>How long the engine waits between those tries, in milliseconds (StateLoadRetryDelayMs).</summary>
        public int StateLoadRetryDelayMs { get; private set; } = 500;

        /// <summary>How many more times a failed write of saved state is tried (StateWriteRetries).</summary>
        public int StateWriteRetries { get; private set; } = 3;

        /// <summary>The wait before the first retry of a failed write in milliseconds; each retry waits twice as long (StateWriteRetryDelayMs).</summary>
        public int StateWriteRetryDelayMs { get; private set; } = 250;

        /// <summary>Days a row of saved state that was set aside is kept before it is removed; 0 keeps every one (StateSetAsideKeepDays).</summary>
        public int StateSetAsideKeepDays { get; private set; } = 30;
        public bool CompileCache { get; private set; } = true;

        /// <summary>The most the compile cache keeps on disk, in megabytes; the entries used longest ago are removed to stay within it. 0 keeps every entry (CompileCacheMaxMegabytes).</summary>
        public int CompileCacheMaxMegabytes { get; private set; } = 256;

        /// <summary>Compile the script API's code on a background thread when the engine starts, once per process.</summary>
        public bool WarmUp { get; private set; } = true;

        /// <summary>"auto", "always" or "never".</summary>
        public string ServiceCallDeferral { get; private set; } = "auto";

        public int ServiceCallThreads { get; private set; } = 4;
        public int ServiceCallTimeoutMs { get; private set; } = 35000;

        public bool ResetThrottle { get; private set; } = true;
        public bool ChatThrottle { get; private set; } = true;
        public bool BotThrottle { get; private set; } = true;
        public bool PhysicsThrottle { get; private set; } = true;
        public bool LinkMessageThrottle { get; private set; } = true;
        public bool NotecardThrottle { get; private set; } = true;
        public bool NotecardCache { get; private set; } = true;
        public bool FormatStringThrottle { get; private set; } = true;
        public bool HttpInFlightThrottle { get; private set; } = true;

        /// <summary>"sl" or "halcyon".</summary>
        public string NotecardPause { get; private set; } = "sl";

        /// <summary>Own key, else [YEngine] AllowGodFunctions, else false.</summary>
        public bool AllowGodFunctions { get; private set; }

        /// <summary>A folder holding the native library, or the library file itself. Null: use SLUA_SHIM_PATH, then the runtimes folder beside the binaries.</summary>
        public string NativeLibraryPath { get; private set; }

        /// <summary>The engine's own folder under <see cref="ScriptEnginesPath"/>: the compile cache and state database live here.</summary>
        public string StateRoot { get; private set; } = Path.Combine("ScriptEngines", EngineIdentity.EngineName);

        public static SLuaSettings Read(IConfigSource source, IEngineLog log)
        {
            var s = new SLuaSettings();
            IConfig c = source?.Configs[EngineIdentity.ConfigSection];
            IConfig yengine = source?.Configs["YEngine"];
            s.AllowGodFunctions = yengine?.GetBoolean("AllowGodFunctions", false) ?? false;
            if (c == null)
                return s;

            s.Enabled = c.GetBoolean("Enabled", false);
            string path = c.GetString("ScriptEnginesPath", s.ScriptEnginesPath);
            s.ScriptEnginesPath = string.IsNullOrWhiteSpace(path) ? "ScriptEngines" : path;
            s.StateRoot = Path.Combine(s.ScriptEnginesPath, EngineIdentity.EngineName);

            s.WorkerThreads = ReadInt(c, "WorkerThreads", s.WorkerThreads, 1, 64, log);
            s.SchedulerThreadPriority = ReadPriority(c, s.SchedulerThreadPriority, log);
            s.QuantaMs = ReadDouble(c, "QuantaMs", s.QuantaMs, 0.1, 1000.0, log);
            s.Watchdog = ReadChoice(c, "Watchdog", s.Watchdog, WatchdogModes, log);
            s.MemoryLimitKiB = ReadMemoryLimit(c, log);
            s.MinTimerInterval = ReadDouble(c, "MinTimerInterval", s.MinTimerInterval, 0.0, 3600.0, log);
            s.MaxEventQueue = ReadInt(c, "MaxEventQueue", s.MaxEventQueue, 1, 100000, log);
            s.EventFrontOfRing = c.GetBoolean("EventFrontOfRing", s.EventFrontOfRing);
            s.ClaimHeaderlessScripts = c.GetBoolean("ClaimHeaderlessScripts", s.ClaimHeaderlessScripts);
            s.KillAfterPunishments = ReadInt(c, "KillAfterPunishments", s.KillAfterPunishments, 1, 100000, log);
            s.StateSaveIntervalMs = ReadInt(c, "StateSaveIntervalMs", s.StateSaveIntervalMs, 100, 3600000, log);
            s.SaveScriptState = c.GetBoolean("SaveScriptState", s.SaveScriptState);
            s.ErrorRateLimit = c.GetBoolean("ErrorRateLimit", s.ErrorRateLimit);
            s.ErrorQuietSeconds = ReadDouble(c, "ErrorQuietSeconds", s.ErrorQuietSeconds, 0.05, 86400.0, log);
            s.StateLoadRetries = ReadInt(c, "StateLoadRetries", s.StateLoadRetries, 0, 100, log);
            s.StateLoadRetryDelayMs = ReadInt(c, "StateLoadRetryDelayMs", s.StateLoadRetryDelayMs, 0, 60000, log);
            s.StateWriteRetries = ReadInt(c, "StateWriteRetries", s.StateWriteRetries, 0, 20, log);
            s.StateWriteRetryDelayMs = ReadInt(c, "StateWriteRetryDelayMs", s.StateWriteRetryDelayMs, 0, 60000, log);
            s.StateSetAsideKeepDays = ReadInt(c, "StateSetAsideKeepDays", s.StateSetAsideKeepDays, 0, 36500, log);
            s.CompileCache = c.GetBoolean("CompileCache", s.CompileCache);
            s.CompileCacheMaxMegabytes = ReadInt(c, "CompileCacheMaxMegabytes", s.CompileCacheMaxMegabytes, 0, 1048576, log);
            s.WarmUp = c.GetBoolean("WarmUp", s.WarmUp);
            s.ServiceCallDeferral = ReadChoice(c, "ServiceCallDeferral", s.ServiceCallDeferral, DeferralModes, log);
            s.ServiceCallThreads = ReadInt(c, "ServiceCallThreads", s.ServiceCallThreads, 1, 64, log);
            s.ServiceCallTimeoutMs = ReadInt(c, "ServiceCallTimeoutMs", s.ServiceCallTimeoutMs, 100, 3600000, log);

            s.ResetThrottle = c.GetBoolean("ResetThrottle", s.ResetThrottle);
            s.ChatThrottle = c.GetBoolean("ChatThrottle", s.ChatThrottle);
            s.BotThrottle = c.GetBoolean("BotThrottle", s.BotThrottle);
            s.PhysicsThrottle = c.GetBoolean("PhysicsThrottle", s.PhysicsThrottle);
            s.LinkMessageThrottle = c.GetBoolean("LinkMessageThrottle", s.LinkMessageThrottle);
            s.NotecardThrottle = c.GetBoolean("NotecardThrottle", s.NotecardThrottle);
            s.NotecardCache = c.GetBoolean("NotecardCache", s.NotecardCache);
            s.FormatStringThrottle = c.GetBoolean("FormatStringThrottle", s.FormatStringThrottle);
            s.HttpInFlightThrottle = c.GetBoolean("HttpInFlightThrottle", s.HttpInFlightThrottle);
            s.NotecardPause = ReadChoice(c, "NotecardPause", s.NotecardPause, NotecardPauses, log);

            s.AllowGodFunctions = c.GetBoolean("AllowGodFunctions", s.AllowGodFunctions);

            string lib = c.GetString("NativeLibraryPath", "");
            s.NativeLibraryPath = string.IsNullOrWhiteSpace(lib) ? null : lib;
            return s;
        }

        private static string ReadChoice(IConfig c, string key, string fallback, string[] allowed, IEngineLog log)
        {
            string value = c.GetString(key, fallback).Trim().ToLowerInvariant();
            if (Array.IndexOf(allowed, value) >= 0)
                return value;
            log.Warn($"[{EngineIdentity.ConfigSection}] {key} = '{c.GetString(key, fallback)}' is not one of {string.Join(", ", allowed)}; using '{fallback}'");
            return fallback;
        }

        /// <summary>A whole number key: a value that is not a number, or outside the range, is logged once and the default is used.</summary>
        private static int ReadInt(IConfig c, string key, int fallback, int min, int max, IEngineLog log)
        {
            if (!c.Contains(key))
                return fallback;
            string text = c.GetString(key, "").Trim();
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) && value >= min && value <= max)
                return value;
            log.Warn($"[{EngineIdentity.ConfigSection}] {key} = '{text}' is not a whole number from {min} to {max}; using {fallback}");
            return fallback;
        }

        /// <summary>As <see cref="ReadInt"/>, for a number with a fraction.</summary>
        private static double ReadDouble(IConfig c, string key, double fallback, double min, double max, IEngineLog log)
        {
            if (!c.Contains(key))
                return fallback;
            string text = c.GetString(key, "").Trim();
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && value >= min && value <= max)
                return value;
            log.Warn($"[{EngineIdentity.ConfigSection}] {key} = '{text}' is not a number from {min.ToString(CultureInfo.InvariantCulture)} to {max.ToString(CultureInfo.InvariantCulture)}; using {fallback.ToString(CultureInfo.InvariantCulture)}");
            return fallback;
        }

        private static ThreadPriority ReadPriority(IConfig c, ThreadPriority fallback, IEngineLog log)
        {
            string text = c.GetString("SchedulerThreadPriority", "");
            if (string.IsNullOrWhiteSpace(text))
                return fallback;
            if (Enum.TryParse(text.Trim(), true, out ThreadPriority priority) && Enum.IsDefined(typeof(ThreadPriority), priority))
                return priority;
            log.Warn($"[{EngineIdentity.ConfigSection}] SchedulerThreadPriority = '{text}' is not a ThreadPriority name; using {fallback}");
            return fallback;
        }

        private static int ReadMemoryLimit(IConfig c, IEngineLog log)
        {
            return ReadInt(c, "MemoryLimitKiB", MemoryLimitCeilingKiB, 1, MemoryLimitCeilingKiB, log);
        }
    }
}
