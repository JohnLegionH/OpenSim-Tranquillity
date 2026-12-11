/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using Nini.Config;
using OpenSim.Framework;
using OpenSim.Region.PhysicsModules.Jolt.Backend;
using OpenSim.Region.PhysicsModules.SharedBase;
using Xunit;
using OMVVector3 = OpenMetaverse.Vector3;
using OMVQuaternion = OpenMetaverse.Quaternion;

namespace OpenSim.Region.PhysicsModules.Jolt.Tests;

/// <summary>
/// The [Jolt] keys that size a region's fixed native memory: MaxBodies, MaxBodyPairs and MaxContactConstraints (all
/// earlier), plus ContactRingCapacity (the contact report ring; 0 = twice MaxContactConstraints) and TempAllocatorBytes
/// (the scratch allocator of one physics update; 0 = the binding's default allocator). Left unset they give the values
/// the module always used. An overflow at a lowered cap is counted, and one warning names the key to raise.
/// </summary>
[Collection(JoltNativeSerial.Name)]
[DeleteScratchFolders]
public class SizingSettingsTests
{
    private const float Heartbeat = 1f / 11f;
    private const float Ground = 25f;
    private uint _id = 100;

    private static JoltScene NewScene(params (string key, string value)[] jolt)
    {
        var config = new IniConfigSource();
        IConfig startup = config.AddConfig("Startup");
        startup.Set("physics", "Jolt");
        startup.Set("meshing", "Meshmerizer");
        startup.Set("DecodedSculptMapPath", ScratchFolders.Create());
        IConfig j = config.AddConfig("Jolt");
        foreach ((string key, string value) in jolt)
            j.Set(key, value);
        var scene = new JoltScene();
        scene.Initialise(config);
        float[] heights = new float[256 * 256];
        Array.Fill(heights, Ground);
        scene.InitialiseWithoutScene("Test Region", 256, 256, heights, 20f, Heartbeat, 15000, 100);
        var mesher = new OpenSim.Region.PhysicsModules.Meshing.Meshmerizer();
        mesher.Initialise(config);
        typeof(JoltScene).GetField("m_mesher", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(scene, mesher);
        return scene;
    }

    private static IniConfigSource Source(params (string key, string value)[] kv)
    {
        var src = new IniConfigSource();
        IConfig cfg = src.AddConfig("Jolt");
        foreach ((string k, string v) in kv)
            cfg.Set(k, v);
        return src;
    }

    // A dense pile of physical boxes that touch each other and the ground: many contacts at once.
    private void Pile(JoltScene scene, int count)
    {
        for (int i = 0; i < count; i++)
            scene.AddPrimShape("box" + i, PrimitiveBaseShape.CreateBox(),
                new OMVVector3(100f + (i % 10) * 0.5f, 100f + (i / 10) * 0.5f, Ground + 0.26f),
                new OMVVector3(0.5f, 0.5f, 0.5f), OMVQuaternion.Identity, true, _id++);
    }

    [Fact]
    public void Unset_keys_keep_the_earlier_sizes()
    {
        var warnings = new List<string>();
        JoltConfig c = JoltConfig.FromConfig(new IniConfigSource(), warnings);
        Assert.Empty(warnings);
        Assert.Equal(0, c.ContactRingCapacity);
        Assert.Equal(0, c.TempAllocatorBytes);

        PhysicsBackendSettings s = c.ToBackendSettings(256, 256, 0f, 15000, 100);
        Assert.Equal(65536, s.MaxBodies);
        Assert.Equal(65536, s.MaxBodyPairs);
        Assert.Equal(16384, s.MaxContactConstraints);
        Assert.Equal(0, s.ContactRingCapacity);
        Assert.Equal(0, s.TempAllocatorBytes);

        JoltScene scene = NewScene();
        try
        {
            PhysicsCapacityStats st = scene.Backend.GetCapacityStats();
            Assert.Equal(16384 * 2, st.ContactRingCapacity);   // twice MaxContactConstraints, as before
            Assert.Equal(0, st.TempAllocatorBytes);
        }
        finally { scene.Dispose(); }
    }

    [Fact]
    public void Configured_sizes_reach_the_backend_and_the_native_system()
    {
        JoltScene scene = NewScene(("MaxBodyPairs", "5000"), ("MaxContactConstraints", "777"),
                                   ("ContactRingCapacity", "1000"), ("TempAllocatorBytes", "2097152"));
        try
        {
            PhysicsCapacityStats st = scene.Backend.GetCapacityStats();
            Assert.Equal(5000, st.MaxBodyPairs);
            Assert.Equal(777, st.MaxContactConstraints);
            Assert.Equal(1000, st.ContactRingCapacity);
            Assert.Equal(2097152, st.TempAllocatorBytes);
            Pile(scene, 20);
            for (int i = 0; i < 10; i++)
                scene.Simulate(Heartbeat);          // steps with the 2 MiB allocator
            Assert.Equal(0, scene.Backend.GetCapacityStats().ContactConstraintsFullSteps);
        }
        finally { scene.Dispose(); }
    }

    [Fact]
    public void An_unset_ring_follows_a_lowered_contact_cap()
    {
        JoltScene scene = NewScene(("MaxContactConstraints", "500"));
        try { Assert.Equal(1000, scene.Backend.GetCapacityStats().ContactRingCapacity); }
        finally { scene.Dispose(); }
    }

    [Fact]
    public void Invalid_values_warn_and_fall_back_to_automatic()
    {
        var warnings = new List<string>();
        JoltConfig c = JoltConfig.FromConfig(Source(("ContactRingCapacity", "-5"), ("TempAllocatorBytes", "lots")), warnings);
        Assert.Equal(2, warnings.Count);
        Assert.Equal(0, c.ContactRingCapacity);
        Assert.Equal(0, c.TempAllocatorBytes);
    }

    [Fact]
    public void A_lowered_contact_cap_overflows_once_in_the_log_and_every_time_in_the_counters()
    {
        JoltScene scene = NewScene(("MaxContactConstraints", "16"));
        try
        {
            Pile(scene, 100);
            for (int i = 0; i < 30; i++)
                scene.Simulate(Heartbeat);

            PhysicsCapacityStats st = scene.Backend.GetCapacityStats();
            Assert.True(st.ContactConstraintsFullSteps > 1, $"only {st.ContactConstraintsFullSteps} steps overflowed");
            Assert.Equal(1, scene.CapacityWarnings);          // one line, however many steps overflowed
            Assert.Contains("ContactConstraintsFull", scene.LastCapacityWarning);
            Assert.Contains("raise [Jolt] MaxContactConstraints", scene.LastCapacityWarning);
        }
        finally { scene.Dispose(); }
    }

    [Fact]
    public void A_lowered_ring_drops_contacts_and_the_peak_shows_how_many_were_wanted()
    {
        JoltScene scene = NewScene(("ContactRingCapacity", "8"));
        try
        {
            Pile(scene, 100);
            for (int i = 0; i < 10; i++)
                scene.Simulate(Heartbeat);

            PhysicsCapacityStats st = scene.Backend.GetCapacityStats();
            Assert.Equal(8, st.ContactRingCapacity);
            Assert.True(st.DroppedContacts > 0, "the ring never overflowed");
            Assert.True(st.ContactRingPeak > 8, $"ring peak {st.ContactRingPeak} does not exceed the capacity");
        }
        finally { scene.Dispose(); }
    }
}
