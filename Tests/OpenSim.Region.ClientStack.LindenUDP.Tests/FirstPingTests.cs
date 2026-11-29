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
/// time the ping was sent back, so no test waits for it.
/// </summary>
public class FirstPingTests : OpenSimTestCase
{
    private const uint Circuit = 812378;
    private static readonly IPEndPoint Viewer = new(IPAddress.Loopback, 9213);

    private readonly CapabilitiesModule m_caps = new();
    private readonly AgentCircuitData m_circuit;
    private readonly TestLLUDPServer m_udp;
    private readonly Scene m_scene;

    public FirstPingTests()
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
        return ((LLClientView)presence.ControllingClient).UDPClient;
    }

    // The id of the latest ping sent on the circuit.
    private static byte LatestPing(LLUDPClient circuit) => unchecked((byte)(circuit.CurrentPingSequence - 1));

    // The viewer's reply to the ping with this id, arriving this long after the latest ping was sent.
    private uint m_sequence = 1;
    private void Reply(LLUDPClient circuit, byte id, int afterMs)
    {
        CompletePingCheckPacket reply = new()
        {
            PingID = new CompletePingCheckPacket.PingIDBlock { PingID = id }
        };
        reply.Header.Sequence = ++m_sequence;
        circuit.m_lastStartpingTimeMS = Util.GetTimeStampMS() - afterMs;
        Receive(reply);
    }

    [Fact]
    public void ANewCircuit_IsPingedAtOnce()
    {
        LLUDPClient circuit = OpenCircuit();

        Assert.Equal(1, circuit.CurrentPingSequence);
        Assert.True(circuit.m_lastStartpingTimeMS > 0);
    }

    [Fact]
    public void TheFirstReply_SetsTheRoundTrip()
    {
        LLUDPClient circuit = OpenCircuit();
        m_udp.SendPing(circuit);

        Reply(circuit, LatestPing(circuit), afterMs: 350);

        Assert.InRange(circuit.PingTimeMS, 280, 420);
    }

    [Fact]
    public void RepliesAfterTheFirst_AreSmoothedAsBefore()
    {
        LLUDPClient circuit = OpenCircuit();
        m_udp.SendPing(circuit);
        Reply(circuit, LatestPing(circuit), afterMs: 350);
        m_udp.SendPing(circuit);

        Reply(circuit, LatestPing(circuit), afterMs: 100);

        // four fifths of 350 and a fifth of 100
        Assert.InRange(circuit.PingTimeMS, 297, 306);
    }

    // A second ping can go out before the first is answered. The time of the first reply is then counted from the wrong
    // ping, so it does not set the round trip; the first reply to the latest ping does.
    [Fact]
    public void AReplyToAnEarlierPing_DoesNotSetTheRoundTrip()
    {
        LLUDPClient circuit = OpenCircuit();
        m_udp.SendPing(circuit);
        byte earlier = LatestPing(circuit);
        m_udp.SendPing(circuit);

        Reply(circuit, earlier, afterMs: 300);
        // smoothed from the start of 20 ms, as every reply was before
        Assert.InRange(circuit.PingTimeMS, 75, 80);

        Reply(circuit, LatestPing(circuit), afterMs: 350);

        Assert.InRange(circuit.PingTimeMS, 280, 420);
    }
}
