/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System.Globalization;
using Nini.Config;
using OpenMetaverse;
using OpenSim.Region.PhysicsModules.Jolt.Harness;
using OpenSim.Region.PhysicsModules.SharedBase;
using Xunit;

namespace OpenSim.Region.PhysicsModules.Jolt.Tests;

/// <summary>
/// A held movement key reaches the region an avatar crosses into a moment after the avatar does: the viewer's first
/// AgentUpdate there carries no key. The avatar keeps the velocity it arrived with through that moment
/// (SetArrivalMomentum), and one whose key was let go still stops within the distance a key let go inside a region takes
/// it, where the region keeps the movement request for 250 ms after the release. Each step here is one 1/45 s physics
/// step. Serial with the other native tests: every scene steps a real backend on the shared job pool.
/// </summary>
[Collection(JoltNativeSerial.Name)]
public class AvatarArrivalHoldTests
{
    private readonly ITestOutputHelper _out;
    public AvatarArrivalHoldTests(ITestOutputHelper output) { _out = output; }

    private void Say(string line) { _out.WriteLine(line); Console.WriteLine(line); }
    private static string F(double v) => v.ToString("0.000", CultureInfo.InvariantCulture);

    private const float Step = 1f / 45f;
    private const int Size = 256;
    private const float Ground = 25f;
    private const float Altitude = 40f;
    private const float Request = 4.096f;              // the request core makes for a held forward key
    private const int KeyArrivesAfter = 6;             // steps (0.133 s) from the avatar's arrival to its held key
    private const int ReleaseDelaySteps = 11;          // steps (0.244 s) inside the 250 ms core keeps a released request

    private static readonly float StandHalf = JoltCharacter.StandHalfFor(Run.AvatarSize);

    private static JoltScene NewScene()
    {
        var config = new IniConfigSource();
        IConfig startup = config.AddConfig("Startup");
        startup.Set("physics", "Jolt");
        startup.Set("meshing", "Meshmerizer");
        config.AddConfig("Jolt").Set("PhysicsStepRate", "0");
        var scene = new JoltScene();
        scene.Initialise(config);
        var heights = new float[Size * Size];
        Array.Fill(heights, Ground);
        scene.InitialiseWithoutScene("Test Region", Size, Size, heights, 20f, Step);
        return scene;
    }

    private static JoltCharacter NewAvatar(JoltScene scene, bool flying)
    {
        float z = Ground + StandHalf + (flying ? Altitude : 0.01f);
        PhysicsActor pa = scene.AddAvatar(99u, "Test User", new Vector3(50f, 128f, z), Run.AvatarSize, 0f, flying);
        pa.SubscribeEvents(100);
        var av = Assert.IsType<JoltCharacter>(pa);
        av.Flying = flying;
        return av;
    }

    // Steps the scene once and returns the avatar's horizontal speed over that step (m/s).
    private static double Advance(JoltScene scene, JoltCharacter av)
    {
        Vector3 a = av.Position;
        scene.Simulate(Step);
        return new Vector2(av.Position.X - a.X, av.Position.Y - a.Y).Length() / Step;
    }

    private static double HoldForwardToSteady(JoltScene scene, JoltCharacter av)
    {
        for (int i = 0; i < 20; i++)
            Advance(scene, av);
        av.TargetVelocity = new Vector3(Request, 0f, 0f);
        for (int i = 0; i < 90; i++)
            Advance(scene, av);
        return Advance(scene, av);
    }

    private static double SteadySpeed(bool flying)
    {
        JoltScene scene = NewScene();
        try { return HoldForwardToSteady(scene, NewAvatar(scene, flying)); }
        finally { scene.Dispose(); }
    }

    // How far a key let go inside a region takes an avatar: the request stays for core's release delay, then goes.
    private static double ReleaseDistance(bool flying)
    {
        JoltScene scene = NewScene();
        try
        {
            JoltCharacter av = NewAvatar(scene, flying);
            HoldForwardToSteady(scene, av);
            float from = av.Position.X;
            for (int i = 0; i < ReleaseDelaySteps; i++)
                Advance(scene, av);
            av.TargetVelocity = Vector3.Zero;
            for (int i = 0; i < 135; i++)
                Advance(scene, av);
            return av.Position.X - from;
        }
        finally { scene.Dispose(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_arriving_avatar_keeps_its_speed_until_its_held_key_reaches_the_region(bool flying)
    {
        double speed = SteadySpeed(flying);
        JoltScene scene = NewScene();
        try
        {
            JoltCharacter av = NewAvatar(scene, flying);
            // a crossing arrival: the avatar is made, then given the velocity it crossed with; the first AgentUpdate
            // has no key, which sends the engine no new movement request
            av.SetArrivalMomentum(new Vector3((float)speed, 0f, 0f));
            double lowest = double.MaxValue;
            for (int i = 0; i < 20; i++)
            {
                if (i == KeyArrivesAfter)
                    av.TargetVelocity = new Vector3(Request, 0f, 0f);
                lowest = Math.Min(lowest, Advance(scene, av));
            }
            Say($"HOLD key after {KeyArrivesAfter} steps, flying {flying}: lowest {F(lowest)} m/s, steady {F(speed)} m/s");
            Assert.True(lowest >= speed - 0.15, $"it slowed to {F(lowest)} m/s from {F(speed)} m/s");
        }
        finally { scene.Dispose(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_arriving_avatar_whose_key_was_let_go_stops_within_the_distance_of_a_release(bool flying)
    {
        double speed = SteadySpeed(flying);
        double release = ReleaseDistance(flying);
        JoltScene scene = NewScene();
        try
        {
            JoltCharacter av = NewAvatar(scene, flying);
            float from = av.Position.X;
            av.SetArrivalMomentum(new Vector3((float)speed, 0f, 0f));
            for (int i = 0; i < 135; i++)
                Advance(scene, av);
            double travelled = av.Position.X - from;
            double last = Advance(scene, av);
            Say($"HOLD no key ever, flying {flying}: travelled {F(travelled)} m, a release inside a region {F(release)} m, at {F(speed)} m/s");
            Assert.True(last < 0.1, $"it is still moving at {F(last)} m/s");
            Assert.True(travelled <= release, $"it went {F(travelled)} m against {F(release)} m for a release inside a region");
        }
        finally { scene.Dispose(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Once_a_key_has_reached_the_region_letting_it_go_stops_the_avatar_with_no_hold(bool flying)
    {
        double speed = SteadySpeed(flying);
        JoltScene scene = NewScene();
        try
        {
            JoltCharacter av = NewAvatar(scene, flying);
            av.SetArrivalMomentum(new Vector3((float)speed, 0f, 0f));
            av.TargetVelocity = new Vector3(Request, 0f, 0f);
            Advance(scene, av);
            av.TargetVelocity = Vector3.Zero;
            Advance(scene, av);
            double next = Advance(scene, av);
            Say($"HOLD key then release, flying {flying}: two steps after the release {F(next)} m/s of {F(speed)} m/s");
            Assert.True(next < speed * 0.85, $"it still ran at {F(next)} m/s of {F(speed)} m/s two steps after the release");
        }
        finally { scene.Dispose(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_momentum_that_is_not_an_arrival_is_not_held(bool flying)
    {
        double speed = SteadySpeed(flying);
        JoltScene scene = NewScene();
        try
        {
            JoltCharacter av = NewAvatar(scene, flying);
            for (int i = 0; i < 20; i++)
                Advance(scene, av);   // standing on the ground before it is given the momentum
            // a teleport with momentum inside the region (TeleportWithMomentum)
            av.SetMomentum(new Vector3((float)speed, 0f, 0f));
            Advance(scene, av);
            double second = Advance(scene, av);
            Say($"HOLD teleport momentum, flying {flying}: second step {F(second)} m/s of {F(speed)} m/s");
            Assert.True(second < speed * 0.85, $"it still ran at {F(second)} m/s of {F(speed)} m/s");
        }
        finally { scene.Dispose(); }
    }
}
