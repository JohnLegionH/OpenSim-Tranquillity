/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SLua.ScriptEngine
{
    /// <summary>
    /// The CPU time the calling thread has used, fine enough to judge one run window of a few milliseconds. The thread times
    /// Windows reports move in ticks of about 15 ms, so on Windows the thread's cycle count is read instead and turned into
    /// seconds with a rate measured once against the stopwatch. On Linux the thread's CPU clock is read directly.
    /// </summary>
    internal static class ThreadCpuClock
    {
        private const int ClockThreadCpuTimeIdLinux = 3;

        [StructLayout(LayoutKind.Sequential)]
        private struct Timespec
        {
            public nint Seconds;
            public nint Nanoseconds;
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentThread();

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryThreadCycleTime(IntPtr thread, out ulong cycles);

        [DllImport("libc.so.6", EntryPoint = "clock_gettime")]
        private static extern int ClockGetTime(int clock, out Timespec time);

        private static readonly Lazy<double> s_cyclesPerSecond = new Lazy<double>(MeasureCyclesPerSecond);

        /// <summary>Seconds of CPU time used by the calling thread, or NaN where it cannot be read. Only differences mean anything.</summary>
        public static double Seconds()
        {
            if (OperatingSystem.IsWindows())
            {
                double rate = s_cyclesPerSecond.Value;
                return rate > 0 && QueryThreadCycleTime(GetCurrentThread(), out ulong cycles) ? cycles / rate : double.NaN;
            }
            if (OperatingSystem.IsLinux() && !s_noLinuxClock)
            {
                // By its file name: "libc" alone does not name a loadable library on every distribution. Where even this
                // fails the time is unknown, and the windows' average decides alone; a turn must not fail over it.
                try
                {
                    if (ClockGetTime(ClockThreadCpuTimeIdLinux, out Timespec t) == 0)
                        return (double)t.Seconds + (long)t.Nanoseconds * 1e-9;
                }
                catch (DllNotFoundException) { s_noLinuxClock = true; }
                catch (EntryPointNotFoundException) { s_noLinuxClock = true; }
            }
            return double.NaN;
        }

        private static volatile bool s_noLinuxClock;

        /// <summary>
        /// Cycles counted per second of running: many short spins, keeping the highest rate. The stopwatch is read outside the
        /// cycle counts, so a spin the system interrupted reads low and never high, and one uninterrupted spin gives the rate.
        /// </summary>
        private static double MeasureCyclesPerSecond()
        {
            IntPtr thread = GetCurrentThread();
            double best = 0;
            long spin = Stopwatch.Frequency / 5000; // 0.2 ms
            for (int i = 0; i < 25; i++)
            {
                long start = Stopwatch.GetTimestamp();
                if (!QueryThreadCycleTime(thread, out ulong before))
                    return 0;
                while (Stopwatch.GetTimestamp() - start < spin) { }
                if (!QueryThreadCycleTime(thread, out ulong after))
                    return 0;
                long ticks = Stopwatch.GetTimestamp() - start;
                best = Math.Max(best, (after - before) * (double)Stopwatch.Frequency / ticks);
            }
            return best;
        }
    }
}
