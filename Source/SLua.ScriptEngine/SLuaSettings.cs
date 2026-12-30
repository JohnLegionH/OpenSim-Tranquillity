/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System.Globalization;
using System.IO;
using Nini.Config;

namespace SLua.ScriptEngine
{
    /// <summary>
    /// The settings in the engine's configuration section, [SLua]. The shipped defaults carry the section with
    /// Enabled = false, so a stock install does not load the engine, and list every key below with its default. Every
    /// default is the value used when the key is not set; none of them changes how another engine behaves.
    /// </summary>
    internal sealed class SLuaSettings
    {
        /// <summary>Loads the engine in the region (Enabled). Off by default.</summary>
        public bool Enabled { get; private set; }

        /// <summary>A folder holding the native library, or the library file itself. Null: use SLUA_SHIM_PATH, then the runtimes folder beside the binaries.</summary>
        public string NativeLibraryPath { get; private set; }

        /// <summary>The base folder; the engine appends its own name to get <see cref="StateRoot"/>.</summary>
        public string ScriptEnginesPath { get; private set; } = "ScriptEngines";

        /// <summary>Keeps compiled scripts on disk so an unchanged script is not compiled again (CompileCache).</summary>
        public bool CompileCache { get; private set; } = true;

        /// <summary>The most the compile cache keeps on disk, in megabytes; the entries used longest ago are removed to stay within it. 0 keeps every entry (CompileCacheMaxMegabytes).</summary>
        public int CompileCacheMaxMegabytes { get; private set; } = 256;

        /// <summary>The engine's own folder under <see cref="ScriptEnginesPath"/>: the compile cache lives here.</summary>
        public string StateRoot { get; private set; } = Path.Combine("ScriptEngines", EngineIdentity.EngineName);

        public static SLuaSettings Read(IConfigSource source, IEngineLog log)
        {
            var s = new SLuaSettings();
            IConfig c = source?.Configs[EngineIdentity.ConfigSection];
            if (c == null)
                return s;

            s.Enabled = c.GetBoolean("Enabled", false);
            string path = c.GetString("ScriptEnginesPath", s.ScriptEnginesPath);
            s.ScriptEnginesPath = string.IsNullOrWhiteSpace(path) ? "ScriptEngines" : path;
            s.StateRoot = Path.Combine(s.ScriptEnginesPath, EngineIdentity.EngineName);
            s.CompileCache = c.GetBoolean("CompileCache", s.CompileCache);
            s.CompileCacheMaxMegabytes = ReadInt(c, "CompileCacheMaxMegabytes", s.CompileCacheMaxMegabytes, 0, 1048576, log);

            string lib = c.GetString("NativeLibraryPath", "");
            s.NativeLibraryPath = string.IsNullOrWhiteSpace(lib) ? null : lib;
            return s;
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
    }
}
