/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using SLua.ScriptEngine.Bindings;
using Xunit;

namespace SLua.ScriptEngine.Tests;

/// <summary>
/// A saved record can arrive from outside the region (an object taken, rezzed or carried across a border, an archive), so reading one
/// must end cleanly on a crafted record: no stack overflow from nested lists and no large allocation from a length the bytes cannot back.
/// </summary>
public class ScriptStateRecordLimitsTests
{
    private const int Marker = 0x5A5A1234;

    /// <summary>A record with one event with one argument; the event index is a marker so its fields can be found and patched.</summary>
    private static byte[] OneEventRecord()
    {
        var record = new ScriptStateRecord
        {
            Engine = "SLua",
            Events = new List<SavedEvent> { new SavedEvent { EventIndex = Marker, Args = new[] { Value.Nil } } },
        };
        return record.Encode();
    }

    private static int FindMarker(byte[] data)
    {
        byte[] m = BitConverter.GetBytes(Marker);
        for (int i = 0; i + 4 <= data.Length; i++)
            if (data[i] == m[0] && data[i + 1] == m[1] && data[i + 2] == m[2] && data[i + 3] == m[3])
                return i;
        throw new InvalidOperationException("marker not found");
    }

    /// <summary>The record with the event's argument count replaced by <paramref name="claim"/> and <paramref name="padding"/> zero bytes added at the end.</summary>
    private static byte[] WithArgumentClaim(int claim, int padding)
    {
        byte[] data = OneEventRecord();
        int at = FindMarker(data) + 4;
        byte[] padded = new byte[data.Length + padding];
        Array.Copy(data, padded, data.Length);
        BitConverter.GetBytes(claim).CopyTo(padded, at);
        return padded;
    }

    private static long AllocatedBy(Action action)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    /// <summary>The record with the event's one argument replaced by lists nested <paramref name="levels"/> deep, written byte by byte so the test does not recurse.</summary>
    private static byte[] WithNestedLists(int levels)
    {
        byte[] data = OneEventRecord();
        int at = FindMarker(data) + 4;                 // the argument count
        int tail = at + 4 + 1;                         // after the count and the one Nil argument
        using var ms = new MemoryStream();
        ms.Write(data, 0, at);
        ms.Write(BitConverter.GetBytes(1));
        for (int i = 0; i < levels; i++)
        {
            ms.WriteByte((byte)Bindings.ValueType.List);
            ms.Write(BitConverter.GetBytes(1));
        }
        ms.WriteByte((byte)Bindings.ValueType.Nil);
        ms.Write(data, tail, data.Length - tail);
        return ms.ToArray();
    }

    [Fact]
    public void ARecordOfNestedListsDeeperThanTheLimitIsRejectedWithoutACrash()
    {
        // 200000 levels: far past the limit, and deep enough to overflow the stack of a reader that recurses without one.
        byte[] data = WithNestedLists(200_000);

        ScriptStateRecord read = ScriptStateRecord.Decode(data, "SLua", out string problem);

        Assert.Null(read);
        Assert.False(string.IsNullOrEmpty(problem));
    }

    [Fact]
    public void ARecordNestedExactlyAtTheLimitStillComesBack()
    {
        ScriptStateRecord read = ScriptStateRecord.Decode(WithNestedLists(ScriptStateRecord.MaxValueDepth), "SLua", out string problem);

        Assert.NotNull(read);
        Assert.Null(problem);
    }

    [Fact]
    public void ARecordNestedOneLevelPastTheLimitIsRejected()
    {
        ScriptStateRecord read = ScriptStateRecord.Decode(WithNestedLists(ScriptStateRecord.MaxValueDepth + 1), "SLua", out string problem);

        Assert.Null(read);
        Assert.False(string.IsNullOrEmpty(problem));
    }

    [Fact]
    public void AListNestedWithinTheLimitStillComesBack()
    {
        Value nested = Value.Int(7);
        for (int i = 0; i < 16; i++)
            nested = Value.List(new[] { nested });
        var record = new ScriptStateRecord { Engine = "SLua", Events = new List<SavedEvent> { new SavedEvent { EventIndex = 1, Args = new[] { nested } } } };

        ScriptStateRecord read = ScriptStateRecord.Decode(record.Encode(), "SLua", out string problem);

        Assert.NotNull(read);
        Assert.Null(problem);
    }

    [Fact]
    public void ALengthLargerThanTheBytesLeftIsRejectedWithoutAllocatingForIt()
    {
        byte[] data = WithArgumentClaim(int.MaxValue / 2, 0);
        ScriptStateRecord read = null;
        string problem = null;

        long allocated = AllocatedBy(() => read = ScriptStateRecord.Decode(data, "SLua", out problem));

        Assert.Null(read);
        Assert.False(string.IsNullOrEmpty(problem));
        Assert.True(allocated < 4 * 1024 * 1024, "allocated " + allocated + " bytes");
    }

    [Fact]
    public void ALengthTheBytesCouldHoldOnlyAsManyTimesOverAsTheValuesCostIsRejectedWithoutAllocatingForIt()
    {
        // Ten million claimed arguments, and ten million bytes behind them: each byte can be a value, and a value costs far more than a byte.
        byte[] data = WithArgumentClaim(10_000_000, 10_000_100);
        ScriptStateRecord read = null;
        string problem = null;

        long allocated = AllocatedBy(() => read = ScriptStateRecord.Decode(data, "SLua", out problem));

        Assert.Null(read);
        Assert.False(string.IsNullOrEmpty(problem));
        Assert.True(allocated < 4 * 1024 * 1024, "allocated " + allocated + " bytes");
    }

    [Fact]
    public void AnEventCountThatTheBytesLeftCannotHoldIsRejected()
    {
        byte[] data = OneEventRecord();
        int at = FindMarker(data) - 4; // the events count sits just before the first event
        BitConverter.GetBytes(1_000_000).CopyTo(data, at);

        ScriptStateRecord read = ScriptStateRecord.Decode(data, "SLua", out string problem);

        Assert.Null(read);
        Assert.False(string.IsNullOrEmpty(problem));
    }
}
