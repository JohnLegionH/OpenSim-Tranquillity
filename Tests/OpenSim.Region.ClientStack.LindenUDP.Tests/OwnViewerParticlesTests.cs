/*
 * Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using OpenMetaverse;
using OpenSim.Framework;
using OpenSim.Region.Framework.Scenes;
using OpenSim.Tests.Common;
using Xunit;

namespace OpenSim.Region.ClientStack.LindenUDP.Tests;

/// <summary>
/// A particle system on an avatar goes in the PSBlock of the avatar's own ObjectUpdate and in no other viewer's.
/// The datagram is read as a viewer reads it, field by field as message_template.msg lays an ObjectUpdate out.
/// </summary>
public class OwnViewerParticlesTests : OpenSimTestCase
{
    private const byte ObjectUpdateId = 12;
    private const int CountIndex = 17;

    public OwnViewerParticlesTests()
    {
        Util.FireAndForgetMethod = FireAndForgetMethod.RegressionTest;
    }

    public override void Dispose()
    {
        Util.FireAndForgetMethod = Util.DefaultFireAndForgetMethod;
        base.Dispose();
    }

    private sealed class Viewer
    {
        public Scene Scene = null!;
        public TestLLUDPServer Server = null!;
        public ScenePresence Presence = null!;
        public LLClientView Client = null!;
    }

    private static Viewer AddViewer()
    {
        Scene scene = new SceneHelpers().SetupScene();
        TestLLUDPServer udpServer = ClientStackHelpers.AddUdpServer(scene);
        ScenePresence presence = ClientStackHelpers.AddChildClient(
            scene, udpServer, TestHelpers.ParseTail(0x1), TestHelpers.ParseTail(0x2), 123456);
        LLClientView client = (LLClientView)presence.ControllingClient;
        client.IsActive = true;
        presence.Appearance = new AvatarAppearance(); // a child agent has none, and an avatar block carries its size
        return new Viewer { Scene = scene, Server = udpServer, Presence = presence, Client = client };
    }

    private static byte[] ZeroDecode(byte[] packet)
    {
        if ((packet[0] & Helpers.MSG_ZEROCODED) == 0)
            return packet;

        List<byte> body = new(packet[..6]);
        for (int i = 6; i < packet.Length; ++i)
        {
            if (packet[i] != 0)
            {
                body.Add(packet[i]);
                continue;
            }
            body.AddRange(new byte[packet[++i]]);
        }
        return body.ToArray();
    }

    /// <summary>What a viewer reads as the PSBlock of the one avatar block of the last ObjectUpdate sent to it.</summary>
    private static byte[] PsBlock(Viewer viewer, ScenePresence avatar) => Fields(viewer, avatar).Particles;

    private sealed record AvatarFields(byte[] Particles, UUID Sound, UUID SoundOwner, float Gain, byte SoundFlags);

    private static AvatarFields Fields(Viewer viewer, ScenePresence avatar)
    {
        viewer.Client.FlushPrimUpdates(); // what the arrivals queued
        viewer.Server.BuffersSent.Clear();
        viewer.Client.SendEntityUpdate(avatar, PrimUpdateFlags.FullUpdate);
        viewer.Client.FlushPrimUpdates();
        byte[] packet = viewer.Server.BuffersSent.Last(b => b.Data.Length > 6 && b.Data[6] == ObjectUpdateId).Data;
        byte[] data = ZeroDecode(packet);

        int pos = CountIndex;
        Assert.Equal(1, data[pos++]);
        pos += 4 + 1; // ID, State
        Assert.Equal(avatar.UUID, new UUID(data, pos));
        pos += 16 + 4 + 1 + 1 + 1 + 12; // FullID to Scale
        pos += 1 + data[pos]; // ObjectData
        pos += 4 + 4 + 23; // ParentID to ProfileHollow
        pos += 2 + Utils.BytesToUInt16(data, pos); // TextureEntry
        pos += 1 + data[pos]; // TextureAnim
        pos += 2 + Utils.BytesToUInt16(data, pos); // NameValue
        pos += 2 + Utils.BytesToUInt16(data, pos); // Data
        pos += 1 + data[pos]; // Text
        pos += 4; // TextColor
        pos += 1 + data[pos]; // MediaURL
        int length = data[pos++];
        byte[] block = data[pos..(pos + length)];
        pos += length;
        pos += 1 + data[pos]; // ExtraParams
        var sound = new UUID(data, pos);
        var owner = new UUID(data, pos + 16);
        float gain = Utils.BytesToFloat(data, pos + 32);
        byte flags = data[pos + 36];
        pos += 16 + 16 + 4 + 1 + 4 + 1 + 12 + 12;
        Assert.Equal(data.Length, pos);
        return new AvatarFields(block, sound, owner, gain, flags);
    }

    private static byte[] Rain()
    {
        var system = new Primitive.ParticleSystem
        {
            CRC = 1,
            Pattern = Primitive.ParticleSystem.SourcePattern.AngleCone,
            BurstRadius = 12f,
            BurstRate = 0.1f,
            BurstPartCount = 4,
            PartMaxAge = 1.2f,
            PartAcceleration = new Vector3(1f, 0f, -20f),
        };
        return system.GetBytes();
    }

    [Fact]
    public void AnAvatarsOwnViewer_ReadsItsParticleSystem()
    {
        Viewer viewer = AddViewer();
        byte[] rain = Rain();
        viewer.Presence.OwnViewerParticles = rain;

        byte[] read = PsBlock(viewer, viewer.Presence);

        Assert.Equal(rain, read);
        var system = new Primitive.ParticleSystem(read, 0);
        Assert.Equal(-20f, system.PartAcceleration.Z);
    }

    [Fact]
    public void AnotherViewer_IsNotSentIt()
    {
        Viewer viewer = AddViewer();
        ScenePresence other = SceneHelpers.AddScenePresence(viewer.Scene, UUID.Random());
        other.OwnViewerParticles = Rain();

        byte[] read = PsBlock(viewer, other);

        Assert.Empty(read);
    }

    [Fact]
    public void WithNoParticleSystem_TheAvatarUpdateIsAsItWas()
    {
        Viewer viewer = AddViewer();

        Assert.Empty(PsBlock(viewer, viewer.Presence));

        viewer.Presence.OwnViewerParticles = Rain();
        viewer.Presence.OwnViewerParticles = null;
        Assert.Empty(PsBlock(viewer, viewer.Presence));
    }

    [Fact]
    public void AParticleSystemTooLongForTheBlock_IsLeftOut()
    {
        Viewer viewer = AddViewer();
        viewer.Presence.OwnViewerParticles = new byte[300];

        Assert.Empty(PsBlock(viewer, viewer.Presence));
    }

    [Fact]
    public void AnAvatarsOwnViewer_ReadsTheLoopAttachedToIt()
    {
        Viewer viewer = AddViewer();
        UUID loop = UUID.Random();
        viewer.Presence.OwnViewerLoopSound = loop;
        viewer.Presence.OwnViewerParticles = Rain();

        AvatarFields read = Fields(viewer, viewer.Presence);

        Assert.Equal(loop, read.Sound);
        Assert.Equal(viewer.Presence.UUID, read.SoundOwner);
        Assert.Equal(1f, read.Gain);
        Assert.Equal((byte)SoundFlags.Loop, read.SoundFlags);
        Assert.Equal(Rain(), read.Particles);
    }

    [Fact]
    public void TheLoopAlone_IsReadWithNoParticleSystem()
    {
        Viewer viewer = AddViewer();
        UUID loop = UUID.Random();
        viewer.Presence.OwnViewerLoopSound = loop;

        AvatarFields read = Fields(viewer, viewer.Presence);

        Assert.Equal(loop, read.Sound);
        Assert.Empty(read.Particles);
    }

    [Fact]
    public void AnotherViewer_IsNotSentTheLoop()
    {
        Viewer viewer = AddViewer();
        ScenePresence other = SceneHelpers.AddScenePresence(viewer.Scene, UUID.Random());
        other.OwnViewerLoopSound = UUID.Random();

        Assert.Equal(UUID.Zero, Fields(viewer, other).Sound);
    }

    [Fact]
    public void WithNoLoop_TheSoundFieldsAreEmpty()
    {
        Viewer viewer = AddViewer();
        viewer.Presence.OwnViewerParticles = Rain();

        AvatarFields read = Fields(viewer, viewer.Presence);

        Assert.Equal(UUID.Zero, read.Sound);
        Assert.Equal(0, read.SoundFlags);
    }
}
