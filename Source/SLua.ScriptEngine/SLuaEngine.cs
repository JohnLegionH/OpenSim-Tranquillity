/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System;
using System.Collections;
using System.Collections.Generic;
using Nini.Config;
using OpenMetaverse;
using OpenSim.Framework;
using OpenSim.Region.Framework.Interfaces;
using OpenSim.Region.Framework.Scenes;
using SLua.ScriptEngine.Bindings;

namespace SLua.ScriptEngine
{
    /// <summary>Loads the native runtime for the engine; false means it is unusable and the engine must not register.</summary>
    internal delegate bool RuntimeLoader(SLuaSettings settings, IEngineLog log);

    /// <summary>
    /// The SLua script engine as a region module. It does nothing unless <c>[SLua] Enabled = true</c>: off, it reads its
    /// settings and stops there, without looking for the native library. On, it loads the native runtime library and checks
    /// its API version; only when that succeeds does it register as one of the region's script engines, under the name
    /// "SLua", so the region lists it to viewers with the others. A library that is missing or of another API version
    /// keeps the engine out of the region with one log line, and the other engines carry on.
    /// <para>
    /// Switched on, the engine takes the scripts that are its own (see <see cref="EngineHeader.Owner"/> and
    /// <see cref="ClaimsScript"/>), compiles them off the region's threads, keeps the compiled form in its compile cache
    /// and answers the viewer's editor with the compile errors. It does not run scripts yet.
    /// </para>
    /// </summary>
    public partial class SLuaEngine : INonSharedRegionModule, IScriptModule
    {
        public event ScriptRemoved OnScriptRemoved;
#pragma warning disable CS0067 // raised once the engine runs scripts
        public event ObjectRemoved OnObjectRemoved;
#pragma warning restore CS0067

        /// <summary>The engine as the region server makes it: the region log and the native library from the configured places.</summary>
        public SLuaEngine() : this(new RegionLog(), NativeRuntime.GateForEngine) { }

        private readonly IEngineLog m_log;
        private readonly RuntimeLoader m_loadRuntime;
        private SLuaSettings m_settings = new SLuaSettings();
        private bool m_enabled;
        private Scene m_scene;

        /// <summary>Builds the loader for a region once the engine is enabled; tests substitute their own.</summary>
        internal delegate IScriptLoader LoaderFactory(SLuaSettings settings, IEngineLog log, Scene scene);

        private readonly LoaderFactory m_loaderFactory;
        private IScriptLoader m_loader;

        /// <summary>The scripts this engine has accepted from a rez, by item.</summary>
        private readonly HashSet<UUID> m_tracked = new HashSet<UUID>();

        internal SLuaEngine(IEngineLog log, RuntimeLoader loadRuntime, LoaderFactory loaderFactory = null)
        {
            m_log = log;
            m_loadRuntime = loadRuntime;
            m_loaderFactory = loaderFactory;
        }

        internal SLuaSettings Settings => m_settings;

        public string Name => EngineIdentity.EngineName;
        public string ScriptEngineName => EngineIdentity.EngineName;
        /// <summary>
        /// An interface no module registers or implements. The region server adds a module that names a replaceable interface
        /// after every module that names none, and skips it only when another module has registered that interface; so the
        /// engine is always loaded, and always added to the region after the other script engines (which name none). It thus
        /// registers behind them, and a module that asks the region for its first script engine gets the one it had before.
        /// </summary>
        public Type ReplaceableInterface => typeof(IAfterOtherScriptEngines);

        /// <summary>The marker <see cref="ReplaceableInterface"/> names. Nothing implements it.</summary>
        internal interface IAfterOtherScriptEngines { }

        public void Initialise(IConfigSource source)
        {
            m_settings = SLuaSettings.Read(source, m_log);
            if (!m_settings.Enabled)
                return;

            // The native runtime is needed before any script can run. If it cannot be used the engine stays out of
            // the region: it logs one line and registers nothing, and the other engines carry on.
            m_enabled = m_loadRuntime(m_settings, m_log);
        }

        public void Close() { }

        public void AddRegion(Scene scene)
        {
            if (!m_enabled) return;
            m_scene = scene;
            m_scene.RegisterModuleInterface<IScriptModule>(this);
            m_scene.StackModuleInterface<IScriptModule>(this);
            try
            {
                m_loader = (m_loaderFactory ?? DefaultLoader)(m_settings, m_log, scene);
                m_loader.FailureUnclaimed += OnFailureUnclaimed;
            }
            catch (Exception e)
            {
                // The engine stays registered but cannot compile: the region and the other engines carry on.
                m_log.Error("The script loader could not be started; scripts given to this engine will not be compiled: " + e);
            }
            m_scene.EventManager.OnRezScript += OnRezScript;
            m_scene.EventManager.OnRemoveScript += OnRemoveScript;
            m_log.Info("Added to region " + scene.RegionInfo.RegionName);
            m_log.Warn("This build of the engine compiles its scripts but does not run them yet: scripts given to it stay stopped");
        }

        public void RemoveRegion(Scene scene)
        {
            if (m_scene == null) return;
            m_scene.EventManager.OnRezScript -= OnRezScript;
            m_scene.EventManager.OnRemoveScript -= OnRemoveScript;
            lock (m_tracked) m_tracked.Clear();
            m_loader?.Dispose();
            m_loader = null;
            m_scene = null;
        }

        public void RegionLoaded(Scene scene) { }

        /// <summary>The caches of this process, by folder, runtime stamp and bound.</summary>
        private static readonly Dictionary<(string, string, long), CompileCache> s_caches = new Dictionary<(string, string, long), CompileCache>();

        /// <summary>
        /// The cache of the engine's folder. A cache counts the entries it wrote and those it found at its first write,
        /// so the regions of one process share one: with one each, the folder could grow to the bound once per region.
        /// </summary>
        internal static CompileCache CacheFor(SLuaSettings settings, string stamp, IEngineLog log)
        {
            string directory = System.IO.Path.GetFullPath(CompileCache.DirectoryFor(settings));
            long maxBytes = settings.CompileCacheMaxMegabytes * 1024L * 1024L;
            lock (s_caches)
            {
                if (!s_caches.TryGetValue((directory, stamp, maxBytes), out CompileCache cache))
                    s_caches[(directory, stamp, maxBytes)] = cache = new CompileCache(directory, stamp, log, maxBytes);
                return cache;
            }
        }

        /// <summary>The loader the engine runs with: the compile cache in the engine's folder (unless switched off) and the region's asset service for text.</summary>
        private static IScriptLoader DefaultLoader(SLuaSettings settings, IEngineLog log, Scene scene)
        {
            CompileCache cache = settings.CompileCache
                ? CacheFor(settings, CompileCache.MakeStamp(Host.Version(), CompileCache.NoBoundFunctions), log)
                : null;
            var compiler = new ScriptCompiler(null, null, log, cache);
            return new ScriptLoader(compiler, new SceneTextSource(scene.AssetService), log, ownsCompiler: true);
        }

        /// <summary>How long GetScriptErrors waits for a compile; the region's own wait for a save is the same 15 seconds.</summary>
        internal static readonly TimeSpan ErrorWaitTimeout = TimeSpan.FromSeconds(15);

        // ---- the region's script events ----

        /// <summary>
        /// Every engine receives every rez with the engine name the region selected. A script whose item carries a
        /// viewer's choice (<see cref="ScriptCompileTargets.CarriesChoice"/>) belongs to the engine the region chose for
        /// it, whatever its first line says, because the region puts that choice ahead of the first line. Any other is
        /// ours exactly when <see cref="EngineHeader.Owner"/> gives it to this engine.
        /// </summary>
        private void OnRezScript(uint localID, UUID itemID, string script, int startParam, bool postOnRez, string engine, int stateSource)
        {
            TaskInventoryItem rezItem = m_scene?.GetSceneObjectPart(localID)?.Inventory?.GetInventoryItem(itemID);
            bool chosenByRegion = rezItem is not null && ScriptCompileTargets.CarriesChoice(rezItem.Flags);
            string owner = chosenByRegion ? engine : EngineHeader.Owner(script, engine, LoadedEngineNames());
            if (owner != ScriptEngineName)
            {
                Disown(itemID);
                return;
            }

            lock (m_tracked) m_tracked.Add(itemID);
            m_loader?.Post(new LoadRequest
            {
                ItemID = itemID,
                AssetID = rezItem?.AssetID ?? UUID.Zero,
                Target = rezItem is null ? ScriptCompileTarget.Unspecified : ScriptCompileTargets.FromFlags(rezItem.Flags),
                Source = script,
            });
        }

        private IEnumerable<string> LoadedEngineNames()
        {
            foreach (IScriptModule module in m_scene?.RequestModuleInterfaces<IScriptModule>() ?? Array.Empty<IScriptModule>())
                if (module != null)
                    yield return module.ScriptEngineName;
        }

        /// <summary>Whether this engine has accepted the item from a rez and has not let go of it.</summary>
        private bool IsTracking(UUID itemID)
        {
            lock (m_tracked) return m_tracked.Contains(itemID);
        }

        /// <summary>The script is no longer this engine's: forget it and its load.</summary>
        private void Disown(UUID itemID)
        {
            lock (m_tracked) m_tracked.Remove(itemID);
            m_loader?.Disown(itemID);
        }

        /// <summary>
        /// A script was taken out. This must not ask the prim's inventory for the item: a script deleted from its prim is
        /// removed inside SceneObjectPartInventory.RemoveInventoryItem, which raises this event while it holds the
        /// task-inventory write lock, and taking the read lock there makes TaskInventoryDictionary give the write lock up.
        /// </summary>
        private void OnRemoveScript(uint localID, UUID itemID)
        {
            if (!IsTracking(itemID))
                return; // not ours
            Disown(itemID);
            OnScriptRemoved?.Invoke(itemID);
        }

        /// <summary>A compile failed and no editor collected the errors: they go to the region log.</summary>
        private void OnFailureUnclaimed(LoadFailure failure)
        {
            if (!IsTracking(failure.ItemID))
                return;
            m_log.Warn($"Script {failure.ItemID} did not compile: {string.Join("; ", failure.Errors)}");
        }

        // ---- IScriptModule ----

        /// <summary>
        /// The compile errors of the load that follows the viewer's save, in the editor's format; empty when it
        /// compiled. Called on the caps thread that answers the save. A script this engine does not own gets an empty
        /// answer, so the engine that owns it is the one that reports.
        /// </summary>
        public ArrayList GetScriptErrors(UUID itemID)
        {
            var list = new ArrayList();
            IScriptLoader loader = m_loader; // RemoveRegion can set it to null on another thread
            if (loader == null || !IsTracking(itemID))
                return list;
            List<string> errors = loader.WaitForCompileErrors(itemID, ErrorWaitTimeout);
            if (errors != null)
                list.AddRange(errors);
            return list;
        }

        /// <summary>True when this engine holds the script compiled. It has not started, so it is not running.</summary>
        public bool HasScript(UUID itemID, out bool running)
        {
            running = false;
            IScriptLoader loader = m_loader;
            return loader != null && IsTracking(itemID) && loader.IsCompiled(itemID);
        }

        // The answers of an engine that runs no script yet.

        public string GetXMLState(UUID itemID) => string.Empty;
        public bool SetXMLState(UUID itemID, string xml) => false;
        public bool PostScriptEvent(UUID itemID, string name, object[] args) => false;
        public bool PostObjectEvent(UUID itemID, string name, object[] args) => false;
        public bool SuspendScript(UUID itemID) => false;
        public bool ResumeScript(UUID itemID) => false;
        public bool GetScriptState(UUID itemID) => false;
        public void SaveAllState() { }
        public void StartProcessing() { }
        public float GetScriptExecutionTime(List<UUID> itemIDs) => 0f;
        public int GetScriptsMemory(List<UUID> itemIDs) => 0;
        public Dictionary<uint, float> GetObjectScriptsExecutionTimes() => new Dictionary<uint, float>();

        public ICollection<ScriptTopStatsData> GetTopObjectStats(float mintime, int minmemory, out float totaltime, out float totalmemory)
        {
            totaltime = 0f;
            totalmemory = 0f;
            return new List<ScriptTopStatsData>();
        }
    }
}
