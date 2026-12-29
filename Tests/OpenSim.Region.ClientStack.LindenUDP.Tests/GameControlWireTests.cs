/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System.Buffers.Binary;
using System.Net;
using OpenMetaverse;
using OpenSim.Framework;
using OpenSim.Region.Framework.Scenes;
using OpenSim.Tests.Common;

namespace OpenSim.Region.ClientStack.LindenUDP.Tests;

/// <summary>
/// The GameControlData message from datagram to inbound queue. The datagrams are built here from the layout in
/// the viewer's message_template.msg, not by the code under test.
/// </summary>
public class GameControlWireTests : OpenSimTestCase
{
    private const byte Zerocoded = 0x80, Reliable = 0x40, AppendedAcks = 0x10;
    private const uint Circuit = 123456;

    private static readonly IPEndPoint Viewer = new(IPAddress.Loopback, 999);   // AddChildClient's endpoint
    private static readonly UUID Agent = TestHelpers.ParseTail(0x1);
    private static readonly UUID Session = TestHelpers.ParseTail(0x2);

    private static readonly short[] Axes = [32767, -32768, 0, 0, 1234, -1];
    private const uint Buttons = 0x80000005u;
    private static readonly short[] ModeAxes = [0, 100, -200, 0, 300];
    private const uint ModeButtons = 0x00010000u;

    private sealed class Server(AgentCircuitManager circuits)
        : TestLLUDPServer(IPAddress.Any, 0, 0, new Nini.Config.IniConfigSource(), circuits)
    {
        public List<GameControlMessage> Queued()
        {
            var taken = new List<GameControlMessage>();
            while (packetInbox.TryTake(out IncomingPacket incoming))
                taken.Add(Assert.IsType<GameControlMessage>(incoming.Packet));
            return taken;
        }

        public int QueuedCount => packetInbox.Count;
    }

    private readonly Scene m_scene;
    private readonly Server m_udp;
    private readonly LLClientView m_client;

    public GameControlWireTests()
    {
        Util.FireAndForgetMethod = FireAndForgetMethod.RegressionTest;
        m_scene = new SceneHelpers().SetupScene();
        m_udp = new Server(m_scene.AuthenticateHandler);
        m_udp.AddScene(m_scene);
        ScenePresence sp = ClientStackHelpers.AddChildClient(m_scene, m_udp, Agent, Session, Circuit);
        m_client = (LLClientView)sp.ControllingClient;
        m_scene.GameControlEnabled = true;
    }

    public override void Dispose()
    {
        Util.FireAndForgetMethod = Util.DefaultFireAndForgetMethod;
        base.Dispose();
    }

    private static byte[] Datagram(uint sequence = 7, byte flags = Reliable, short[]? axes = null,
        uint[]? buttons = null, short[]? modeAxes = null, uint[]? modeButtons = null, UUID? session = null)
    {
        var bytes = new List<byte> { flags, 0, 0, 0, 0, 0, 33 };
        bytes.AddRange(Agent.GetBytes());
        bytes.AddRange((session ?? Session).GetBytes());
        bytes.Add(200);     // Packet
        bytes.Add(2);       // ActionMode

        void Shorts(short[] values)
        {
            bytes.Add((byte)values.Length);
            foreach (short v in values)
            {
                var two = new byte[2];
                BinaryPrimitives.WriteInt16LittleEndian(two, v);
                bytes.AddRange(two);
            }
        }
        void Words(uint[] values)
        {
            bytes.Add((byte)values.Length);
            foreach (uint v in values)
            {
                var four = new byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(four, v);
                bytes.AddRange(four);
            }
        }
        Shorts(axes ?? Axes);
        Words(buttons ?? [Buttons]);
        Shorts(modeAxes ?? ModeAxes);
        Words(modeButtons ?? [ModeButtons]);

        byte[] datagram = bytes.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(datagram.AsSpan(1), sequence);
        return datagram;
    }

    private static byte[] ZeroCode(byte[] plain)
    {
        var buffer = (byte[])plain.Clone();
        buffer[0] |= Zerocoded;
        var encoded = new byte[plain.Length * 2 + 8];
        int length = Helpers.ZeroEncode(buffer, buffer.Length, encoded);
        return encoded[..length];
    }

    private static byte[] WithAcks(byte[] body, params uint[] acks)
    {
        var bytes = new List<byte>(body);
        bytes[0] |= AppendedAcks;
        foreach (uint ack in acks)
        {
            var four = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(four, ack);
            bytes.AddRange(four);
        }
        bytes.Add((byte)acks.Length);
        return bytes.ToArray();
    }

    private void Receive(byte[] datagram, int? length = null)
    {
        // full size: the server may take it into its buffer pool
        UDPPacketBuffer buffer = new(Viewer) { DataLength = length ?? datagram.Length };
        Array.Clear(buffer.Data);
        Buffer.BlockCopy(datagram, 0, buffer.Data, 0, datagram.Length);
        m_udp.PacketReceived(buffer);
    }

    private static void AssertEveryField(GameControlMessage m, uint sequence)
    {
        Assert.Equal(Agent, m.AgentID);
        Assert.Equal(Session, m.SessionID);
        Assert.Equal(200, m.Sequence);
        Assert.Equal(2, m.ActionMode);
        Assert.Equal(Axes, m.Axes);
        Assert.Equal(new[] { Buttons }, m.Buttons);
        Assert.Equal(ModeAxes, m.ModeAxes);
        Assert.Equal(new[] { ModeButtons }, m.ModeButtons);
        Assert.Equal(sequence, m.Header.Sequence);
        Assert.True(m.Header.Reliable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMessage_IsQueuedWithEveryField_AndAcked(bool zerocoded)
    {
        byte[] datagram = Datagram();

        Receive(zerocoded ? ZeroCode(datagram) : datagram);

        AssertEveryField(Assert.Single(m_udp.Queued()), 7);
        Assert.Equal(1, m_client.UDPClient.PendingAcks.Count);
        Assert.Equal(0, m_udp.IncomingMalformedPacketCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AppendedAcks_AreRead(bool zerocoded)
    {
        byte[] datagram = zerocoded ? ZeroCode(Datagram()) : Datagram();

        Receive(WithAcks(datagram, 11, 0, 0x01020304));

        GameControlMessage m = Assert.Single(m_udp.Queued());
        AssertEveryField(m, 7);
        Assert.True(m.Header.AppendedAcks);
        Assert.Equal(new uint[] { 0x01020304, 0, 11 }, m.Header.AckList);   // last first, as the library reads them
    }

    [Fact]
    public void EmptyBlocks_AreRead()
    {
        Receive(ZeroCode(Datagram(axes: [], buttons: [], modeAxes: [], modeButtons: [])));

        GameControlMessage m = Assert.Single(m_udp.Queued());
        Assert.Empty(m.Axes);
        Assert.Empty(m.Buttons);
        Assert.Empty(m.ModeAxes);
        Assert.Empty(m.ModeButtons);
    }

    [Fact]
    public void AResend_IsQueuedOnce()
    {
        Receive(Datagram());
        Receive(Datagram());

        Assert.Single(m_udp.Queued());
    }

    [Fact]
    public void AnotherSessionsIds_AreNotQueued()
    {
        Receive(Datagram());
        Assert.Single(m_udp.Queued());      // control

        Receive(Datagram(sequence: 8, session: UUID.Random()));

        Assert.Equal(0, m_udp.QueuedCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void TruncatedAtAnyLength_IsDroppedAsMalformed(bool zerocoded, bool acks)
    {
        byte[] whole = zerocoded ? ZeroCode(Datagram()) : Datagram();
        if (acks)
            whole = WithAcks(whole, 0x0B0C0D0E, 0x15161718);     // no zero byte: none reads as "no acks"
        Receive(whole);
        Assert.Single(m_udp.Queued());      // control: the whole datagram is good

        for (int length = 0; length < whole.Length; length++)
        {
            int before = m_udp.IncomingMalformedPacketCount;

            Receive(whole[..length], length);

            Assert.True(m_udp.QueuedCount == 0, $"queued at length {length}");
            Assert.True(m_udp.IncomingMalformedPacketCount == before + 1, $"not counted at length {length}");
        }
    }

    [Theory]
    [InlineData(41)]        // Axes count: after 7 header bytes and 34 of AgentData
    [InlineData(54)]        // Buttons
    [InlineData(59)]        // ModeAxes
    [InlineData(70)]        // ModeButtons
    public void ABlockCountBeyondTheData_IsDroppedAsMalformed(int countAt)
    {
        byte[] datagram = Datagram();
        datagram[countAt] = 255;

        Receive(datagram);

        Assert.Equal(0, m_udp.QueuedCount);
        Assert.Equal(1, m_udp.IncomingMalformedPacketCount);
        Receive(Datagram(sequence: 8));
        Assert.Single(m_udp.Queued());      // control: the circuit goes on working
    }

    public static TheoryData<byte[]> Broken()
    {
        byte[] good = Datagram();
        byte[] tooManyAcks = WithAcks(good, 1);
        tooManyAcks[^1] = 255;

        byte[] zeroRuns = new byte[1000];
        good.AsSpan(0, 7).CopyTo(zeroRuns);
        zeroRuns[0] |= Zerocoded;
        for (int i = 8; i < zeroRuns.Length; i += 2)
            zeroRuns[i] = 255;

        byte[] loneZero = [.. ZeroCode(good), 0];

        byte[] trailing = [.. good, 1];
        return new TheoryData<byte[]> { trailing, tooManyAcks, zeroRuns, loneZero };
    }

    [Theory]
    [MemberData(nameof(Broken))]
    public void OversizedOrBroken_IsDroppedAsMalformed(byte[] datagram)
    {
        Receive(Datagram(sequence: 6));
        Assert.Single(m_udp.Queued());      // control

        Receive(datagram);

        Assert.Equal(0, m_udp.QueuedCount);
        Assert.Equal(1, m_udp.IncomingMalformedPacketCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WithGameControlOff_TheMessageIsAnUnknownOne(bool zerocoded)
    {
        m_scene.GameControlEnabled = false;
        byte[] datagram = zerocoded ? ZeroCode(Datagram()) : Datagram();

        Receive(datagram);

        // as for any message number the OpenMetaverse package does not know: counted, not acked, not queued
        Assert.Equal(0, m_udp.QueuedCount);
        Assert.Equal(1, m_udp.IncomingMalformedPacketCount);
        Assert.Equal(0, m_client.UDPClient.PendingAcks.Count);
    }
}
