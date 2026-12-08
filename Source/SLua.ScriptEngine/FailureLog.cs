/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace SLua.ScriptEngine
{
    /// <summary>
    /// Writes failures of a script (a host function that threw, a failure inside the runtime, a compiler crash) to the region log, at most
    /// one full Error entry per key per window (60 seconds by default). A script that fails on every event would otherwise write a stack
    /// trace for each one. Failures inside the window are counted; the next entry for that key says how many were left out.
    /// </summary>
    internal sealed class FailureLog
    {
        public const double DefaultWindowSeconds = 60.0;

        /// <summary>Above this many keys, entries whose window has passed are dropped, so a long-running region does not collect one entry per script that ever failed.</summary>
        private const int PruneAbove = 1024;

        private sealed class Entry
        {
            public double WindowStart;
            public int Suppressed;
        }

        private static readonly Stopwatch s_clock = Stopwatch.StartNew();

        private readonly IEngineLog m_log;
        private readonly Func<double> m_now;
        private readonly double m_window;
        private readonly Dictionary<string, Entry> m_entries = new Dictionary<string, Entry>();

        /// <param name="log">The region log; with none, failures are dropped.</param>
        /// <param name="now">Seconds on a clock that never goes back; the process's own stopwatch when none is given.</param>
        public FailureLog(IEngineLog log, Func<double> now = null, double windowSeconds = DefaultWindowSeconds)
        {
            m_log = log;
            m_now = now ?? (() => s_clock.Elapsed.TotalSeconds);
            m_window = windowSeconds;
        }

        /// <summary>Writes the message as an Error entry unless this key already wrote one inside the window, in which case the failure is only counted.</summary>
        public void Error(string key, string message)
        {
            if (m_log == null)
                return;
            double now = m_now();
            int left = 0;
            lock (m_entries)
            {
                if (m_entries.TryGetValue(key, out Entry entry) && now - entry.WindowStart < m_window)
                {
                    entry.Suppressed++;
                    return;
                }
                if (entry != null)
                {
                    left = entry.Suppressed;
                    entry.Suppressed = 0;
                    entry.WindowStart = now;
                }
                else
                {
                    if (m_entries.Count >= PruneAbove)
                        Prune(now);
                    m_entries[key] = new Entry { WindowStart = now };
                }
            }
            m_log.Error(left == 0
                ? message
                : message + $" ({left} further failure{(left == 1 ? "" : "s")} of this script since the last entry {(left == 1 ? "was" : "were")} not logged)");
        }

        private void Prune(double now)
        {
            var stale = new List<string>();
            foreach (KeyValuePair<string, Entry> pair in m_entries)
                if (now - pair.Value.WindowStart >= m_window)
                    stale.Add(pair.Key);
            foreach (string key in stale)
                m_entries.Remove(key);
        }
    }
}
