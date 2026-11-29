/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System.Net;
using OpenMetaverse;
using OpenMetaverse.Packets;
using OpenSim.Framework;
using OpenSim.Framework.Monitoring;
using OpenSim.Framework.Servers;
using OpenSim.Framework.Servers.HttpServer;
using OpenSim.Region.CoreModules.Framework;
using OpenSim.Region.Framework.Scenes;
using OpenSim.Tests.Common;
using Xunit;

namespace OpenSim.Region.ClientStack.LindenUDP.Tests;

/// <summary>
/// The round trip the region reads on a circuit that has only just opened. A reply's time is made here by moving the
/// time its ping was sent back, so no test waits for it.
/// </summary>
public class RoundTripSeedTests : OpenSimTestCase
{
    private const uint Circuit = 812378;
    private static readonly IPEndPoint Viewer = new(IPAddress.Loopback, 9213);

    private readonly CapabilitiesModule m_caps = new();
    private readonly AgentCircuitData m_circuit;
    private readonly TestLLUDPServer m_udp;
    private readonly Scene m_scene;
    private LLClientView m_client;
    private uint m_sequence = 1;

    public RoundTripSeedTests()
    {
        Util.FireAndForgetMethod = FireAndForgetMethod.RegressionTest;
        StatsManager.SimExtraStats = new SimExtraStatsCollector();

        // a server (never started) for the caps; OpenSimTestCase removes it again before the next test
        MainServer.Instance.AddHttpServer(new BaseHttpServer(99996));

        m_scene = new SceneHelpers().SetupScene();
        SceneHelpers.SetupSceneModules(m_scene, m_caps);

        m_circuit = SceneHelpers.GenerateAgentData(UUID.Random());
        m_circuit.child = true;
        m_circuit.CapsPath = UUID.Random().ToString();
        m_scene.AuthenticateHandler.AddNewCircuit(Circuit, m_circuit);
        m_caps.SetAgentCapsSeeds(m_circuit);
        m_caps.CreateCaps(m_circuit.AgentID, Circuit);
        m_caps.ActivateCaps(Circuit);

        m_udp = ClientStackHelpers.AddUdpServer(m_scene);
    }

    public override void Dispose()
    {
        Util.FireAndForgetMethod = Util.DefaultFireAndForgetMethod;
        base.Dispose();
    }

    private void Receive(Packet packet)
    {
        byte[] bytes = packet.ToBytes();
        // full size: the server may take it into its buffer pool
        UDPPacketBuffer buffer = new(Viewer) { DataLength = bytes.Length };
        Buffer.BlockCopy(bytes, 0, buffer.Data, 0, bytes.Length);
        m_udp.PacketReceived(buffer);
    }

    private LLUDPClient OpenCircuit()
    {
        UseCircuitCodePacket packet = new()
        {
            CircuitCode = new UseCircuitCodePacket.CircuitCodeBlock
            {
                Code = Circuit,
                ID = m_circuit.AgentID,
                SessionID = m_circuit.SessionID
            }
        };
        packet.Header.Reliable = true;
        packet.Header.Sequence = 1;
        Receive(packet);

        ScenePresence presence = m_scene.GetScenePresence(m_circuit.AgentID);
        Assert.NotNull(presence);
        m_client = (LLClientView)presence.ControllingClient;
        return m_client.UDPClient;
    }

    // A circuit with the three pings that seed its round trip sent, ids 0, 1 and 2.
    private LLUDPClient OpenCircuitWithThreePings()
    {
        LLUDPClient circuit = OpenCircuit();
        m_udp.SendDueSeedPing(circuit, circuit.NextSeedPingMS);
        m_udp.SendDueSeedPing(circuit, circuit.NextSeedPingMS);
        Assert.Equal(3, circuit.CurrentPingSequence);
        return circuit;
    }

    private CompletePingCheckPacket PingReply(byte id)
    {
        CompletePingCheckPacket reply = new()
        {
            PingID = new CompletePingCheckPacket.PingIDBlock { PingID = id }
        };
        reply.Header.Sequence = ++m_sequence;
        return reply;
    }

    // The viewer's reply to the ping with this id, arriving this long after that ping was sent.
    private void Reply(LLUDPClient circuit, byte id, int afterMs)
    {
        CompletePingCheckPacket reply = PingReply(id);
        circuit.PingSentMS[id] = Util.GetTimeStampMS() - afterMs;
        Receive(reply);
    }

    [Fact]
    public void ANewCircuit_IsPingedAtOnce()
    {
        LLUDPClient circuit = OpenCircuit();

        Assert.Equal(1, circuit.CurrentPingSequence);
    }

    [Fact]
    public void TheSecondAndThirdPings_FollowAbout200MsApart_AndNoFourth()
    {
        double before = Util.GetTimeStampMS();
        LLUDPClient circuit = OpenCircuit();
        double secondDue = circuit.NextSeedPingMS;
        Assert.InRange(secondDue, before + 200, Util.GetTimeStampMS() + 200);

        m_udp.SendDueSeedPing(circuit, secondDue - 1);
        Assert.Equal(1, circuit.CurrentPingSequence);
        m_udp.SendDueSeedPing(circuit, secondDue);
        Assert.Equal(2, circuit.CurrentPingSequence);

        double thirdDue = circuit.NextSeedPingMS;
        Assert.Equal(secondDue + 200, thirdDue, 3);
        m_udp.SendDueSeedPing(circuit, thirdDue - 1);
        Assert.Equal(2, circuit.CurrentPingSequence);
        m_udp.SendDueSeedPing(circuit, thirdDue);
        Assert.Equal(3, circuit.CurrentPingSequence);

        m_udp.SendDueSeedPing(circuit, thirdDue + 10000);
        Assert.Equal(3, circuit.CurrentPingSequence);
    }

    [Fact]
    public void TheOutgoingPacketHandler_SendsADueSeedPing()
    {
        LLUDPClient circuit = OpenCircuit();
        circuit.NextSeedPingMS = 0;

        m_udp.RunOutgoingHandler(m_client);

        Assert.Equal(2, circuit.CurrentPingSequence);
    }

    // A true round trip of 350 ms, and the reply to the first ping 1500 ms later than that. It comes in after the
    // other two, or before them.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALateFirstReply_DoesNotSetTheRoundTrip(bool lateOneComesFirst)
    {
        LLUDPClient circuit = OpenCircuitWithThreePings();

        if (lateOneComesFirst)
            Reply(circuit, 0, afterMs: 1850);
        Reply(circuit, 1, afterMs: 350);
        Reply(circuit, 2, afterMs: 350);
        if (!lateOneComesFirst)
            Reply(circuit, 0, afterMs: 1850);

        Assert.InRange(circuit.PingTimeMS, 280, 420);
    }

    [Fact]
    public void AReplyToAnEarlierPing_IsTimedFromThatPing()
    {
        LLUDPClient circuit = OpenCircuitWithThreePings();

        Reply(circuit, 0, afterMs: 350);

        Assert.InRange(circuit.PingTimeMS, 345, 420);
    }

    [Fact]
    public void AViewerLateOnAllThree_IsReportedAsSuch()
    {
        LLUDPClient circuit = OpenCircuitWithThreePings();

        Reply(circuit, 0, afterMs: 1950);
        Reply(circuit, 1, afterMs: 1900);
        Reply(circuit, 2, afterMs: 1850);

        Assert.InRange(circuit.PingTimeMS, 1845, 1920);
    }

    [Fact]
    public void TheSeed_IsNoMoreThan2000Ms()
    {
        LLUDPClient circuit = OpenCircuitWithThreePings();

        Reply(circuit, 0, afterMs: 5000);

        Assert.Equal(2000, circuit.m_pingMS);
    }

    [Fact]
    public void LaterReplies_AreSmoothedAsBefore_EachTimedFromItsOwnPing()
    {
        LLUDPClient circuit = OpenCircuitWithThreePings();
        Reply(circuit, 0, afterMs: 350);
        Reply(circuit, 1, afterMs: 360);
        Reply(circuit, 2, afterMs: 370);
        m_udp.SendPing(circuit);
        m_udp.SendPing(circuit);

        Reply(circuit, 3, afterMs: 100);

        // four fifths of 350 and a fifth of 100
        Assert.InRange(circuit.PingTimeMS, 297, 310);
    }

    // PingIDs are one byte, so they come round again. A later ping with a seed ping's id is an ordinary ping.
    [Fact]
    public void AnIdThatComesRoundAgain_IsSmoothed()
    {
        LLUDPClient circuit = OpenCircuitWithThreePings();
        Reply(circuit, 1, afterMs: 350);
        for (int i = 3; i <= 256; i++)
            m_udp.SendPing(circuit);

        Reply(circuit, 0, afterMs: 100);

        Assert.InRange(circuit.PingTimeMS, 297, 310);
    }

    // A reply with an id the region has no send time for is handled as every reply was before this change: timed from
    // the latest ping.
    [Fact]
    public void AReplyWithNoSendTimeRecorded_IsTimedFromTheLatestPing()
    {
        LLUDPClient circuit = OpenCircuitWithThreePings();
        Reply(circuit, 0, afterMs: 350);
        circuit.m_lastStartpingTimeMS = Util.GetTimeStampMS() - 100;

        Receive(PingReply(200));

        Assert.InRange(circuit.PingTimeMS, 297, 310);
    }
}
