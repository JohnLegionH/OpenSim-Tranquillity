/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Npgsql;
using OpenMetaverse;
using OpenSim.Data.PGSQL;
using Xunit;

namespace OpenSim.Region.Framework.RegionStore.Tests;

/// <summary>
/// A region extra setting that PostgreSQL refuses to write reaches the store's caller as an exception. The server
/// here is a stand-in that accepts the connection and the transaction and answers the write with an error.
/// </summary>
public class PGSQLRegionExtraFailureTests : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private string _sqlState;

    public PGSQLRegionExtraFailureTests()
    {
        _listener.Start();
        _ = Serve();
    }

    public void Dispose() => _listener.Stop();

    // 23502 is an ordinary refusal; after 53100 (disk full) the client library has already ended the transaction.
    [Theory]
    [InlineData("23502")]
    [InlineData("53100")]
    public void SaveExtra_WhenTheServerRefusesTheWrite_Throws(string sqlState)
    {
        _sqlState = sqlState;
        PGSQLSimulationData store = Store();

        PostgresException error = Assert.Throws<PostgresException>(
            () => store.SaveExtra(UUID.Random(), "example_setting", "value"));

        Assert.Equal(sqlState, error.SqlState);
    }

    // 23502 is an ordinary refusal; after 53100 (disk full) the client library has already ended the transaction.
    [Theory]
    [InlineData("23502")]
    [InlineData("53100")]
    public void RemoveExtra_WhenTheServerRefusesTheWrite_Throws(string sqlState)
    {
        _sqlState = sqlState;
        PGSQLSimulationData store = Store();

        PostgresException error = Assert.Throws<PostgresException>(
            () => store.RemoveExtra(UUID.Random(), "example_setting"));

        Assert.Equal(sqlState, error.SqlState);
    }

    // Initialise runs the migrations, which the stand-in cannot answer, so only the connection string is set.
    private PGSQLSimulationData Store()
    {
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        PGSQLSimulationData store = new();
        typeof(PGSQLSimulationData).GetField("m_connectionString", BindingFlags.Instance | BindingFlags.NonPublic)
            .SetValue(store, $"Host=127.0.0.1;Port={port};Username=test;Database=test;SSL Mode=Disable;" +
                "Server Compatibility Mode=NoTypeLoading;Pooling=false;Timeout=10;Command Timeout=10");
        return store;
    }

    private async Task Serve()
    {
        try
        {
            using TcpClient client = await _listener.AcceptTcpClientAsync();
            using NetworkStream stream = client.GetStream();

            // The startup message has no type byte.
            await ReadBody(stream);
            await Send(stream, 'R', new byte[4]);
            await Send(stream, 'S', Text("server_version\016.0\0"));
            await Send(stream, 'S', Text("client_encoding\0UTF8\0"));
            await Send(stream, 'S', Text("standard_conforming_strings\0on\0"));
            await Send(stream, 'Z', Text("I"));

            byte[] type = new byte[1];
            while (await stream.ReadAsync(type) == 1)
            {
                await ReadBody(stream);
                if (type[0] == 'Q')
                {
                    await Send(stream, 'C', Text("BEGIN\0"));
                    await Send(stream, 'Z', Text("T"));
                }
                else if (type[0] == 'S')
                {
                    await Send(stream, 'E', Text($"SERROR\0VERROR\0C{_sqlState}\0Mrefused\0\0"));
                    await Send(stream, 'Z', Text("E"));
                }
                else if (type[0] == 'X')
                {
                    return;
                }
            }
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
        {
        }
    }

    private static byte[] Text(string value) => Encoding.ASCII.GetBytes(value);

    private static async Task ReadBody(NetworkStream stream)
    {
        byte[] length = new byte[4];
        await stream.ReadExactlyAsync(length);
        byte[] body = new byte[IPAddress.NetworkToHostOrder(BitConverter.ToInt32(length)) - 4];
        await stream.ReadExactlyAsync(body);
    }

    private static async Task Send(NetworkStream stream, char type, byte[] body)
    {
        byte[] message = new byte[5 + body.Length];
        message[0] = (byte)type;
        BitConverter.GetBytes(IPAddress.HostToNetworkOrder(body.Length + 4)).CopyTo(message, 1);
        body.CopyTo(message, 5);
        await stream.WriteAsync(message);
    }
}
