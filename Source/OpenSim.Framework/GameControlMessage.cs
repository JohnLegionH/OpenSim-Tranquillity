/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System.Buffers.Binary;
using OpenMetaverse;
using OpenMetaverse.Packets;

namespace OpenSim.Framework;

/// <summary>
/// The viewer's GameControlData message (High 33, Zerocoded), read by the region itself so that it does not
/// depend on the OpenMetaverse package knowing the message.
/// </summary>
/// <remarks>
/// Layout: the GameControlData entry in the Linden Lab viewer's scripts/messages/message_template.msg
/// (release 26.5): AgentData (AgentID, SessionID, a one-byte sequence number, a one-byte action mode), then four
/// variable blocks, each a one-byte count followed by its items: Axes (signed 16-bit), Buttons (unsigned 32-bit),
/// ModeAxes (signed 16-bit), ModeButtons (unsigned 32-bit).
///
/// It is a <see cref="Packet"/> so that acks, resends, the ID check and the inbound queue treat it like any
/// other message. The region only reads it; it is never serialised.
/// </remarks>
public sealed class GameControlMessage : Packet
{
    private const byte MessageNumber = 33;

    /// <summary>
    /// The value the OpenMetaverse <see cref="PacketType"/> enum gives High-frequency message 33 (High
    /// frequency is 0x30000 plus the message number).
    /// </summary>
    public const PacketType MessageType = (PacketType)(0x30000 + MessageNumber);

    // Flags, sequence number, extra-header length: the part of a datagram that is never zero-coded.
    private const int FixedHeaderLength = 6;
    private const int AgentDataLength = 34;

    // Room for the longest message the layout allows (four blocks of 255 items) with the largest extra header.
    private const int MaxDecodedLength = 4096;

    public UUID AgentID;
    public UUID SessionID;
    /// <summary>The viewer's one-byte sequence number (the template's "Packet" field).</summary>
    public byte Sequence;
    public byte ActionMode;
    public short[] Axes = [];
    public uint[] Buttons = [];
    public short[] ModeAxes = [];
    public uint[] ModeButtons = [];

    public GameControlMessage()
    {
        Type = MessageType;
        HasVariableBlocks = true;
        NeedValidateIDs = true;
        Header = new Header { Frequency = PacketFrequency.High, ID = MessageNumber };
    }

    public override bool ValidIDs(UUID session, UUID agent) => session == SessionID && agent == AgentID;

    public override int Length =>
        FixedHeaderLength + 1 + AgentDataLength
        + 4 + Axes.Length * 2 + Buttons.Length * 4 + ModeAxes.Length * 2 + ModeButtons.Length * 4;

    /// <summary>Whether a datagram carries this message, zero-coded or not. Says nothing about its contents.</summary>
    public static bool IsGameControl(byte[] data, int length)
    {
        if (length <= FixedHeaderLength)
            return false;
        int at = FixedHeaderLength + data[5];
        return at < length && data[at] == MessageNumber;
    }

    /// <summary>
    /// Reads a datagram for which <see cref="IsGameControl"/> is true. Returns null if it is short, broken or
    /// longer than its contents. Reads nothing at or beyond <paramref name="length"/> and does not throw.
    /// </summary>
    public static GameControlMessage Read(byte[] data, int length)
    {
        if (data is null || length > data.Length || !IsGameControl(data, length))
            return null;

        byte flags = data[0];
        int bodyStart = FixedHeaderLength + data[5];
        int end = length;

        // Appended acks sit after the body and are never zero-coded: 4 bytes each, then a count byte.
        uint[] acks = null;
        if ((flags & Helpers.MSG_APPENDED_ACKS) != 0)
        {
            int count = data[--end];
            if (end - count * 4 <= bodyStart)
                return null;
            acks = new uint[count];
            for (int i = 0; i < count; i++)
            {
                end -= 4;
                acks[i] = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(end, 4));
            }
        }

        bool zerocoded = (flags & Helpers.MSG_ZEROCODED) != 0;
        Span<byte> decoded = stackalloc byte[zerocoded ? MaxDecodedLength : 0];
        scoped ReadOnlySpan<byte> body = data.AsSpan(bodyStart, end - bodyStart);
        if (zerocoded)
        {
            int decodedLength = ZeroDecode(body, decoded);
            if (decodedLength < 0)
                return null;
            body = decoded[..decodedLength];
        }

        GameControlMessage message = new();
        if (!message.ReadBody(body))
            return null;

        message.Header.Reliable = (flags & Helpers.MSG_RELIABLE) != 0;
        message.Header.Resent = (flags & Helpers.MSG_RESENT) != 0;
        message.Header.Zerocoded = (flags & Helpers.MSG_ZEROCODED) != 0;
        message.Header.AppendedAcks = acks is not null;
        message.Header.AckList = acks;
        message.Header.Sequence = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(1, 4));
        return message;
    }

    /// <summary>Expands each 0x00 n pair to n zero bytes. Returns the length, or -1 if broken or too long.</summary>
    private static int ZeroDecode(ReadOnlySpan<byte> source, Span<byte> into)
    {
        int written = 0;
        for (int i = 0; i < source.Length; i++)
        {
            if (source[i] != 0)
            {
                if (written >= into.Length)
                    return -1;
                into[written++] = source[i];
                continue;
            }

            if (++i >= source.Length || source[i] > into.Length - written)
                return -1;
            into.Slice(written, source[i]).Clear();
            written += source[i];
        }
        return written;
    }

    // body: the message number, AgentData and the four blocks
    private bool ReadBody(ReadOnlySpan<byte> body)
    {
        if (body.Length < 1 + AgentDataLength)
            return false;

        int at = 1;
        AgentID = new UUID(body.Slice(at, 16).ToArray(), 0);
        SessionID = new UUID(body.Slice(at + 16, 16).ToArray(), 0);
        Sequence = body[at + 32];
        ActionMode = body[at + 33];
        at += AgentDataLength;

        if (!TryReadShorts(body, ref at, out Axes) || !TryReadFlags(body, ref at, out Buttons)
            || !TryReadShorts(body, ref at, out ModeAxes) || !TryReadFlags(body, ref at, out ModeButtons))
            return false;

        return at == body.Length;
    }

    private static bool TryReadShorts(ReadOnlySpan<byte> body, ref int at, out short[] values)
    {
        values = [];
        if (at >= body.Length)
            return false;
        int count = body[at++];
        if (count * 2 > body.Length - at)
            return false;

        values = new short[count];
        for (int i = 0; i < count; i++, at += 2)
            values[i] = BinaryPrimitives.ReadInt16LittleEndian(body.Slice(at, 2));
        return true;
    }

    private static bool TryReadFlags(ReadOnlySpan<byte> body, ref int at, out uint[] values)
    {
        values = [];
        if (at >= body.Length)
            return false;
        int count = body[at++];
        if (count * 4 > body.Length - at)
            return false;

        values = new uint[count];
        for (int i = 0; i < count; i++, at += 4)
            values[i] = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(at, 4));
        return true;
    }

    public override void FromBytes(byte[] bytes, ref int i, ref int packetEnd, byte[] zeroBuffer) => throw NotUsed();

    public override void FromBytes(Header header, byte[] bytes, ref int i) => throw NotUsed();

    public override byte[] ToBytes() => throw NotUsed();

    public override byte[][] ToBytesMultiple() => throw NotUsed();

    private static NotSupportedException NotUsed() =>
        new("GameControlData is read with GameControlMessage.Read and is never sent by the region.");
}
