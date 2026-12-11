/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

// Memory profile of the Jolt module: what one region's fixed native allocations commit, and how much of the
// body-pair, contact-constraint and contact-ring capacity three heavy scenes use.
//
//   --memory-profile attribution            private bytes added by each allocation of one region, by varying one size at a time
//   --memory-profile scene <a|b|c> [...]    one scene at the given caps: peaks, capacity errors, time per step
//   --memory-profile sweep <a|b|c>          the least value of each cap at which the scene reports no capacity error
//
// Scenes: a = 2000 physical boxes dropped together into one pile; b = 50 physical cars driving; c = 1000 physical
// boxes resting against each other on the terrain.
//
// Jolt does not report how many body pairs or contact constraints a step used, only whether a cap filled
// (PhysicsUpdateError). The sweep finds the least cap with no error by bisection; the contact ring's peak is read
// from the backend (PhysicsCapacityStats.ContactRingPeak).

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Nini.Config;
using OpenMetaverse;
using OpenSim.Framework;
using OpenSim.Region.PhysicsModules.Jolt.Backend;
using OpenSim.Region.PhysicsModules.SharedBase;

namespace OpenSim.Region.PhysicsModules.Jolt.Harness;

public static class MemoryProfile
{
    [DllImport("psapi.dll")]
    private static extern bool GetProcessMemoryInfo(IntPtr process, out ProcessMemoryCounters counters, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCounters
    {
        public int Cb;
        public int PageFaultCount;
        public UIntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
            QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage;
    }

    /// <summary>Private (committed) bytes of this process: PagefileUsage, which is what Task Manager calls commit.</summary>
    private static long Private()
    {
        GetProcessMemoryInfo(Process.GetCurrentProcess().Handle, out ProcessMemoryCounters c, Marshal.SizeOf<ProcessMemoryCounters>());
        return (long)(ulong)c.PagefileUsage;
    }

    private static long WorkingSet()
    {
        GetProcessMemoryInfo(Process.GetCurrentProcess().Handle, out ProcessMemoryCounters c, Marshal.SizeOf<ProcessMemoryCounters>());
        return (long)(ulong)c.WorkingSetSize;
    }

    private static long ManagedCommitted()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        return GC.GetGCMemoryInfo().TotalCommittedBytes;
    }

    private static string Mb(long bytes) => (bytes / 1048576.0).ToString("0.00", CultureInfo.InvariantCulture);

    public static int Run(string[] args, TextWriter output)
    {
        string mode = args.Length > 0 ? args[0] : "";
        var jolt = new Dictionary<string, string>();
        double seconds = 30;
        string scene = args.Length > 1 ? args[1] : "a";
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] == "--jolt")
            {
                string kv = args[++i];
                int eq = kv.IndexOf('=');
                jolt[kv[..eq].Trim()] = kv[(eq + 1)..].Trim();
            }
            else if (args[i] == "--seconds")
                seconds = double.Parse(args[++i], CultureInfo.InvariantCulture);
        }
        switch (mode)
        {
            case "attribution": return Attribution(output);
            case "scene": Report(output, scene, RunScene(scene, jolt, seconds, 0)); return 0;
            case "sweep": return Sweep(scene, seconds, output);
            default:
                output.WriteLine("--memory-profile attribution | scene <a|b|c> [--jolt K=V] [--seconds S] | sweep <a|b|c> [--seconds S]");
                return 2;
        }
    }

    private static JoltScene NewScene(string name, Dictionary<string, string> jolt)
    {
        var config = new IniConfigSource();
        IConfig startup = config.AddConfig("Startup");
        startup.Set("physics", "Jolt");
        startup.Set("meshing", "Meshmerizer");
        IConfig section = config.AddConfig("Jolt");
        foreach (KeyValuePair<string, string> kv in jolt)
            section.Set(kv.Key, kv.Value);
        var scene = new JoltScene();
        scene.Initialise(config);
        scene.InitialiseWithoutScene(name, Course.Size, Course.Size, Course.Heightmap(0f), Course.Water, 1f / 11f);
        return scene;
    }

    // ---- attribution ----------------------------------------------------------------------------------------------

    private static int Attribution(TextWriter o)
    {
        // The first scene loads the native library and starts the shared job pools; keep it up so those are not charged
        // to the scenes measured below.
        JoltScene warm = NewScene("Warm", new Dictionary<string, string> { ["MaxBodies"] = "1024", ["MaxBodyPairs"] = "1024", ["MaxContactConstraints"] = "1024" });
        for (int i = 0; i < 5; i++) warm.Simulate(1f / 11f);

        o.WriteLine("what,private_MB,working_set_MB,managed_committed_MB,native_private_MB");
        long Native(long priv, long man) => priv - man;
        void Row(string what, long dPriv, long dWs, long dMan)
            => o.WriteLine($"{what},{Mb(dPriv)},{Mb(dWs)},{Mb(dMan)},{Mb(dPriv - dMan)}");

        // A scene at the given sizes: private bytes after the scene exists and has stepped once, minus before.
        void Scene(string label, Dictionary<string, string> cfg)
        {
            long man0 = ManagedCommitted(), p0 = Private(), w0 = WorkingSet();
            JoltScene s = NewScene(label, cfg);
            s.Simulate(1f / 11f);
            long man1 = ManagedCommitted(), p1 = Private(), w1 = WorkingSet();
            Row(label, p1 - p0, w1 - w0, man1 - man0);
            s.Dispose();
        }

        Dictionary<string, string> C(int bodies, int pairs, int cons) => new()
            { ["MaxBodies"] = bodies.ToString(), ["MaxBodyPairs"] = pairs.ToString(), ["MaxContactConstraints"] = cons.ToString() };

        Scene("scene defaults (65536/65536/16384)", new());
        Scene("scene min (1024/1024/1024)", C(1024, 1024, 1024));
        Scene("scene bodies 65536, pairs 1024, constraints 1024", C(65536, 1024, 1024));
        Scene("scene bodies 1024, pairs 65536, constraints 1024", C(1024, 65536, 1024));
        Scene("scene bodies 1024, pairs 1024, constraints 16384", C(1024, 1024, 16384));
        Scene("scene bodies 1024, pairs 1024, constraints 65536", C(1024, 1024, 65536));
        Scene("scene bodies 262144, pairs 1024, constraints 1024", C(262144, 1024, 1024));
        Scene("scene bodies 1024, pairs 262144, constraints 1024", C(1024, 262144, 1024));

        // The scratch allocator on its own.
        foreach (uint size in new uint[] { 1u << 20, 10u << 20, 32u << 20 })
        {
            long man0 = ManagedCommitted(), p0 = Private(), w0 = WorkingSet();
            var t = JoltPhysicsSharp.TempAllocator.CreateImplWithMallocFallback(size);
            long p1 = Private(), w1 = WorkingSet();
            Row($"TempAllocator.CreateImplWithMallocFallback({size >> 20} MiB)", p1 - p0, w1 - w0, 0);
            t.Dispose();
        }
        {
            long p0 = Private(), w0 = WorkingSet();
            var t = JoltPhysicsSharp.TempAllocator.CreateDefault();
            long p1 = Private(), w1 = WorkingSet();
            Row("TempAllocator.CreateDefault()", p1 - p0, w1 - w0, 0);
            t.Dispose();
        }
        {
            long p0 = Private(), w0 = WorkingSet();
            var t = JoltPhysicsSharp.TempAllocator.CreateMalloc();
            long p1 = Private(), w1 = WorkingSet();
            Row("TempAllocator.CreateMalloc()", p1 - p0, w1 - w0, 0);
            t.Dispose();
        }

        // A job pool as the backend makes it (2048 jobs, 8 barriers), one thread.
        {
            long p0 = Private(), w0 = WorkingSet();
            var pool = new JoltPhysicsSharp.JobSystemThreadPool(new JoltPhysicsSharp.JobSystemThreadPoolConfig { maxJobs = 2048, maxBarriers = 8, numThreads = 1 });
            long p1 = Private(), w1 = WorkingSet();
            Row("JobSystemThreadPool(2048 jobs, 8 barriers, 1 thread)", p1 - p0, w1 - w0, 0);
            pool.Dispose();
        }
        {
            long p0 = Private(), w0 = WorkingSet();
            var pool = new JoltPhysicsSharp.JobSystemThreadPool(new JoltPhysicsSharp.JobSystemThreadPoolConfig { maxJobs = 16384, maxBarriers = 8, numThreads = 1 });
            long p1 = Private(), w1 = WorkingSet();
            Row("JobSystemThreadPool(16384 jobs, 8 barriers, 1 thread)", p1 - p0, w1 - w0, 0);
            pool.Dispose();
        }

        // The contact report ring on its own: the managed array.
        {
            long m0 = ManagedCommitted();
            var ring = new ContactReport[32768];
            long m1 = ManagedCommitted();
            o.WriteLine($"ContactReport[32768] managed,{Mb(m1 - m0)},,,");
            GC.KeepAlive(ring);
            o.WriteLine($"sizeof(ContactReport)={Marshal.SizeOf<ContactReport>()}");
        }
        o.Flush();
        warm.Dispose();
        return 0;
    }

    // ---- scenes ---------------------------------------------------------------------------------------------------

    public sealed class SceneResult
    {
        public string Scene;
        public Dictionary<string, string> Config;
        public int Bodies, PeakActive, RingCapacity, RingPeak;
        public long ManifoldFull, PairFull, ConstraintsFull, Dropped;
        public double StepMsMean, StepMsMax, WallSeconds;
        public double MaxSpeed, MeanSpeedEnd;
        public int Steps;
        public bool Failed;
        public long PrivateDelta;
    }

    private static readonly Vector3 CarSize = new(3f, 1.5f, 0.7f);

    private static SceneResult RunScene(string which, Dictionary<string, string> cfg, double seconds, int unused)
    {
        var rng = new Random(12345);
        long p0 = Private();
        JoltScene scene = NewScene("Profile " + which, cfg);
        var bodies = new List<PhysicsActor>();
        uint id = 3000;
        int beats = (int)(seconds * 11);
        var cars = new List<PhysicsActor>();

        switch (which)
        {
            case "a":
                // 2000 boxes of 0.5 m dropped together from a 10 m by 10 m column, 3 m to 43 m up.
                for (int i = 0; i < 2000; i++)
                {
                    var p = new Vector3(120f + (float)rng.NextDouble() * 10f, 120f + (float)rng.NextDouble() * 10f,
                                        Course.Ground + 3f + (float)rng.NextDouble() * 40f);
                    var rot = Quaternion.CreateFromEulers((float)rng.NextDouble() * 6f, (float)rng.NextDouble() * 6f, (float)rng.NextDouble() * 6f);
                    PhysicsActor pa = scene.AddPrimShape("pile box", PrimitiveBaseShape.CreateBox(), p, new Vector3(0.5f, 0.5f, 0.5f), rot, true, id++);
                    pa.Density = 1000f;
                    bodies.Add(pa);
                }
                break;
            case "c":
                // 1000 boxes of 0.5 m on a 32 by 32 grid, face to face, 2 cm above the ground.
                for (int i = 0; i < 1000; i++)
                {
                    int x = i % 32, y = i / 32;
                    var p = new Vector3(100f + x * 0.5f, 100f + y * 0.5f, Course.Ground + 0.27f);
                    PhysicsActor pa = scene.AddPrimShape("contact box", PrimitiveBaseShape.CreateBox(), p, new Vector3(0.5f, 0.5f, 0.5f),
                                                         Quaternion.Identity, true, id++);
                    pa.Density = 1000f;
                    bodies.Add(pa);
                }
                break;
            case "b":
                // 50 cars, 6 m apart in a 10 by 5 grid, each with a forward linear motor.
                for (int i = 0; i < 50; i++)
                {
                    int x = i % 10, y = i / 10;
                    var p = new Vector3(20f + x * 6f, 40f + y * 6f, Course.Ground + CarSize.Z * 0.5f + 0.05f);
                    PhysicsActor pa = scene.AddPrimShape("car", PrimitiveBaseShape.CreateBox(), p, CarSize, Quaternion.Identity, true, id++);
                    pa.Density = 300f;
                    pa.VehicleType = (int)Vehicle.TYPE_CAR;
                    pa.VehicleVectorParam((int)Vehicle.LINEAR_MOTOR_DIRECTION, new Vector3(8f, 0f, 0f));
                    pa.VehicleFloatParam((int)Vehicle.LINEAR_MOTOR_TIMESCALE, 1f);
                    pa.VehicleFloatParam((int)Vehicle.LINEAR_MOTOR_DECAY_TIMESCALE, 1000f);
                    bodies.Add(pa);
                    cars.Add(pa);
                }
                break;
            default: throw new ArgumentException("scene a, b or c");
        }

        var r = new SceneResult { Scene = which, Config = cfg, Bodies = bodies.Count };
        var clock = Stopwatch.StartNew();
        double stepSum = 0;
        for (int b = 0; b < beats; b++)
        {
            var t = Stopwatch.StartNew();
            scene.Simulate(1f / 11f);
            double ms = t.Elapsed.TotalMilliseconds;
            stepSum += ms;
            r.StepMsMax = Math.Max(r.StepMsMax, ms);
            PhysicsCapacityStats s = scene.CapacityStats();
            r.PeakActive = Math.Max(r.PeakActive, s.ActiveBodyCount);
            r.Steps++;
        }
        PhysicsCapacityStats f = scene.CapacityStats();
        r.WallSeconds = clock.Elapsed.TotalSeconds;
        r.StepMsMean = stepSum / Math.Max(1, r.Steps);
        r.ManifoldFull = f.ManifoldCacheFullSteps;
        r.PairFull = f.BodyPairCacheFullSteps;
        r.ConstraintsFull = f.ContactConstraintsFullSteps;
        r.RingCapacity = f.ContactRingCapacity;
        r.RingPeak = f.ContactRingPeak;
        r.Dropped = f.DroppedContacts;
        foreach (PhysicsActor pa in bodies)
        {
            float v = pa.Velocity.Length();
            r.MeanSpeedEnd += v / bodies.Count;
            if (float.IsNaN(pa.Position.Z) || pa.Position.Z < Course.Ground - 5f) r.Failed = true;
        }
        if (cars.Count > 0)
            r.MaxSpeed = cars.Max(c => (double)c.Velocity.Length());
        r.PrivateDelta = Private() - p0;
        scene.Dispose();
        return r;
    }

    private static void Report(TextWriter o, string which, SceneResult r)
    {
        string cfg = string.Join(" ", r.Config.Select(kv => kv.Key + "=" + kv.Value));
        o.WriteLine($"scene {which} [{cfg}] bodies={r.Bodies} steps={r.Steps} peakActive={r.PeakActive} ringPeak={r.RingPeak}/{r.RingCapacity} dropped={r.Dropped} " +
                    $"manifoldFull={r.ManifoldFull} pairFull={r.PairFull} constraintsFull={r.ConstraintsFull} stepMs mean={r.StepMsMean:0.00} max={r.StepMsMax:0.0} " +
                    $"endMeanSpeed={r.MeanSpeedEnd:0.000} carMaxSpeed={r.MaxSpeed:0.0} lost={r.Failed} wall={r.WallSeconds:0.0}s");
        o.Flush();
    }

    private static bool Clean(SceneResult r) => r.ManifoldFull == 0 && r.PairFull == 0 && r.ConstraintsFull == 0 && r.Dropped == 0;

    // ---- sweep ----------------------------------------------------------------------------------------------------

    private static int Sweep(string which, double seconds, TextWriter o)
    {
        // Peaks at the default caps: the baseline everything else is compared with.
        SceneResult def = RunScene(which, new(), seconds, 0);
        Report(o, which, def);
        o.WriteLine($"default caps clean={Clean(def)}");

        // MaxContactConstraints: the least value with no ContactConstraintsFull or ManifoldCacheFull, the others at their defaults.
        int cons = Bisect(which, seconds, "MaxContactConstraints", 64, 16384, o, r => r.ConstraintsFull == 0 && r.ManifoldFull == 0);
        int pairs = Bisect(which, seconds, "MaxBodyPairs", 64, 65536, o, r => r.PairFull == 0);
        // The ring: the least capacity with no dropped contact (the caps at their defaults).
        int ring = Bisect(which, seconds, "ContactRingCapacity", 64, 32768, o, r => r.Dropped == 0);
        o.WriteLine($"RESULT scene {which}: least MaxContactConstraints {cons}, least MaxBodyPairs {pairs}, least ContactRingCapacity {ring}, ringPeak {def.RingPeak}, peakActive {def.PeakActive}, bodies {def.Bodies}");
        o.Flush();
        return 0;
    }

    // Least value in [lo, hi] for which `ok` holds, assuming it holds at hi; resolution about 3 %.
    private static int Bisect(string which, double seconds, string key, int lo, int hi, TextWriter o, Func<SceneResult, bool> ok)
    {
        SceneResult atLo = RunScene(which, new() { [key] = lo.ToString() }, seconds, 0);
        Report(o, which, atLo);
        if (ok(atLo)) return lo;
        while (hi - lo > Math.Max(8, lo / 32))
        {
            int mid = (int)Math.Sqrt((double)lo * hi);
            if (mid <= lo || mid >= hi) mid = (lo + hi) / 2;
            SceneResult r = RunScene(which, new() { [key] = mid.ToString() }, seconds, 0);
            Report(o, which, r);
            if (ok(r)) hi = mid; else lo = mid;
        }
        return hi;
    }
}
