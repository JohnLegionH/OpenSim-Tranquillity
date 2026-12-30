/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using InWorldz.Phlox.VM;
using OpenMetaverse;
using SLua.ScriptEngine.Bindings;

namespace SLua.ScriptEngine
{
    /// <summary>One event that waited in a script's queue.</summary>
    internal sealed class SavedEvent
    {
        public int EventIndex;
        public Value[] Args = Array.Empty<Value>();

        /// <summary>The detected objects of the event (a toucher, a sensed object, a collider); null for none.</summary>
        public DetectedRecord[] Detected;
    }

    /// <summary>One of the script's attributes the API keeps in its runtime state (a repeating sensor, a volume detect, taken controls) with its values.</summary>
    internal sealed class SavedMisc
    {
        public int Key;
        public object[] Values = Array.Empty<object>();
    }

    /// <summary>
    /// What the engine saves of a script besides the runtime's own blob: the engine that owns the record, whether the script
    /// runs or was stopped by a fault (and why), its LSL state, the time left on its timer and on a sleep, the events that waited,
    /// and its listens. Times are seconds left, so a restart a day later gives the script the time it had left, not a time that
    /// has gone by.
    /// </summary>
    internal sealed class ScriptStateRecord
    {
        /// <summary>The layout of <see cref="Encode"/>; a record of another layout is not read.</summary>
        public const int FormatVersion = 3;

        /// <summary>The layout before the constants' hash; it is still read, with no hash.</summary>
        private const int LayoutWithoutConstants = 2;

        /// <summary>The engine that wrote the record and owns it.</summary>
        public string Engine = "";

        public ScriptLanguage Language;

        /// <summary>The hash of the constants compiled into the script (layout 3); empty when the record does not say.</summary>
        public string ConstantsHash = "";

        /// <summary>The Running flag at the time of the save.</summary>
        public bool Running = true;

        /// <summary>The script was stopped by a fault or a kill and had not been reset or set running since.</summary>
        public bool Faulted;

        public int FaultKind;
        public string FaultMessage = "";

        /// <summary>The LSL state the script was in (0 for the first, and for an SLua script).</summary>
        public int LslState;

        /// <summary>The timer interval in force, in seconds (0 for none), and the time left before its next tick.</summary>
        public double TimerInterval;
        public double TimerLeft;

        /// <summary>The interval the runtime's LLTimers last asked for (SLua), which the host compares with after each step.</summary>
        public double SluaTimer;

        /// <summary>What was left of the script's sleep, in seconds (0 when it was not sleeping).</summary>
        public double SleepLeft;

        /// <summary>The floor llMinEventDelay set, and the time left before the next handler may start.</summary>
        public double MinEventDelay;
        public double NextEventIn;

        /// <summary>The script's attributes the API keeps (layout 2).</summary>
        public List<SavedMisc> Misc = new List<SavedMisc>();

        /// <summary>The permission record the script holds (layout 2): who granted, what, the owner then, the Experience it came from, and whether it is a claim still waiting for its granter.</summary>
        public string PermsGranter;
        public int PermsMask;
        public string PermsOwner;
        public string PermsExperience;
        public bool PermsUnverified;

        public List<SavedEvent> Events = new List<SavedEvent>();
        public List<ActiveListen> Listens = new List<ActiveListen>();

        /// <summary>The runtime's own state of the script (slua_serialize); empty for a script a fault stopped.</summary>
        public byte[] Native = Array.Empty<byte>();

        private const string Mark = "SLSR";
        private const string Trailer = "END!";

        /// <summary>The record as bytes: the mark and layout, the engine, the fields in the order above, and a trailer that tells a record cut short.</summary>
        public byte[] Encode()
        {
            using var stream = new MemoryStream();
            using (var w = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(Encoding.ASCII.GetBytes(Mark));
                w.Write(FormatVersion);
                w.Write(Engine ?? "");
                w.Write((int)Language);
                w.Write(Running);
                w.Write(Faulted);
                w.Write(FaultKind);
                w.Write(FaultMessage ?? "");
                w.Write(LslState);
                w.Write(TimerInterval);
                w.Write(TimerLeft);
                w.Write(SluaTimer);
                w.Write(SleepLeft);
                w.Write(MinEventDelay);
                w.Write(NextEventIn);
                w.Write(Events.Count);
                foreach (SavedEvent e in Events)
                {
                    w.Write(e.EventIndex);
                    WriteValues(w, e.Args);
                    WriteDetected(w, e.Detected);
                }
                w.Write(Listens.Count);
                foreach (ActiveListen l in Listens)
                {
                    w.Write(l.Handle);
                    w.Write(l.Channel);
                    WriteText(w, l.Name);
                    WriteText(w, l.Key);
                    WriteText(w, l.Message);
                    w.Write(l.Inactive);
                    w.Write(l.RegexBitfield);
                    WriteText(w, l.HostKey);
                }
                w.Write(Misc.Count);
                foreach (SavedMisc m in Misc)
                {
                    w.Write(m.Key);
                    w.Write(m.Values?.Length ?? 0);
                    foreach (object v in m.Values ?? Array.Empty<object>())
                        WriteObject(w, v);
                }
                WriteText(w, PermsGranter);
                w.Write(PermsMask);
                WriteText(w, PermsOwner);
                WriteText(w, PermsExperience);
                w.Write(PermsUnverified);
                w.Write(Native?.Length ?? 0);
                if (Native != null)
                    w.Write(Native);
                w.Write(ConstantsHash ?? "");
                w.Write(Encoding.ASCII.GetBytes(Trailer));
            }
            return stream.ToArray();
        }

        /// <summary>
        /// The record in these bytes, or null with the reason in <paramref name="problem"/>: bytes that are not a record, a record of
        /// another layout, one that was cut short, and one that another engine wrote.
        /// </summary>
        public static ScriptStateRecord Decode(byte[] data, string engine, out string problem) =>
            Inspect(data, engine, out ScriptStateRecord record, out problem) == RecordReading.Ok ? record : null;

        /// <summary>What reading saved bytes found.</summary>
        internal enum RecordReading
        {
            Ok,

            /// <summary>A record, but another engine wrote it: not this engine's to read or to throw away.</summary>
            OtherEngine,

            /// <summary>Not a record this engine can read: damaged, cut short, or of another layout.</summary>
            Unreadable,
        }

        /// <summary>Reads the bytes and says why they could not be read, telling a record of another engine from bytes that are no record at all.</summary>
        internal static RecordReading Inspect(byte[] data, string engine, out ScriptStateRecord record, out string problem)
        {
            record = null;
            problem = null;
            if (data == null || data.Length < Mark.Length + 4)
            {
                problem = "it is too short to be a saved script record";
                return RecordReading.Unreadable;
            }
            if (Encoding.ASCII.GetString(data, 0, Mark.Length) != Mark)
            {
                problem = "it is not a saved script record";
                return RecordReading.Unreadable;
            }
            int layout = BitConverter.ToInt32(data, Mark.Length);
            if (layout != FormatVersion && layout != LayoutWithoutConstants)
            {
                problem = $"it has layout {layout}, this engine reads layout {FormatVersion}";
                return RecordReading.Unreadable;
            }
            try
            {
                using var r = new BinaryReader(new MemoryStream(data, Mark.Length + 4, data.Length - Mark.Length - 4), Encoding.UTF8);
                string owner = r.ReadString();
                if (owner != engine)
                {
                    problem = $"it was written by the engine '{owner}', this is '{engine}'";
                    return RecordReading.OtherEngine;
                }
                record = new ScriptStateRecord { Engine = owner };
                record.Language = (ScriptLanguage)r.ReadInt32();
                record.Running = r.ReadBoolean();
                record.Faulted = r.ReadBoolean();
                record.FaultKind = r.ReadInt32();
                record.FaultMessage = r.ReadString();
                record.LslState = r.ReadInt32();
                record.TimerInterval = r.ReadDouble();
                record.TimerLeft = r.ReadDouble();
                record.SluaTimer = r.ReadDouble();
                record.SleepLeft = r.ReadDouble();
                record.MinEventDelay = r.ReadDouble();
                record.NextEventIn = r.ReadDouble();
                var limits = new DecodeLimits();
                int events = r.ReadInt32();
                CheckCount(events, r, MinEventBytes, limits);
                for (int i = 0; i < events; i++)
                    record.Events.Add(new SavedEvent { EventIndex = r.ReadInt32(), Args = ReadValues(r, limits), Detected = ReadDetected(r, limits) });
                int listens = r.ReadInt32();
                CheckCount(listens, r, MinListenBytes, limits);
                for (int i = 0; i < listens; i++)
                {
                    record.Listens.Add(new ActiveListen
                    {
                        Handle = r.ReadInt32(),
                        Channel = r.ReadInt32(),
                        Name = ReadText(r),
                        Key = ReadText(r),
                        Message = ReadText(r),
                        Inactive = r.ReadBoolean(),
                        RegexBitfield = r.ReadInt32(),
                        HostKey = ReadText(r),
                    });
                }
                int misc = r.ReadInt32();
                CheckCount(misc, r, MinMiscBytes, limits);
                for (int i = 0; i < misc; i++)
                {
                    var m = new SavedMisc { Key = r.ReadInt32() };
                    int count = r.ReadInt32();
                    CheckCount(count, r, 1, limits);
                    m.Values = new object[count];
                    for (int j = 0; j < count; j++)
                        m.Values[j] = ReadObject(r);
                    record.Misc.Add(m);
                }
                record.PermsGranter = ReadText(r);
                record.PermsMask = r.ReadInt32();
                record.PermsOwner = ReadText(r);
                record.PermsExperience = ReadText(r);
                record.PermsUnverified = r.ReadBoolean();
                int native = r.ReadInt32();
                CheckCount(native, r, 1, null);
                record.Native = r.ReadBytes(native);
                if (record.Native.Length != native)
                    throw new EndOfStreamException();
                if (layout == FormatVersion)
                    record.ConstantsHash = r.ReadString();
                byte[] trailer = r.ReadBytes(Trailer.Length);
                if (Encoding.ASCII.GetString(trailer) != Trailer)
                    throw new EndOfStreamException();
                return RecordReading.Ok;
            }
            catch (Exception e) when (e is EndOfStreamException || e is IOException || e is ArgumentException || e is FormatException || e is OverflowException || e is OutOfMemoryException)
            {
                record = null;
                problem = "it was cut short or damaged (" + e.GetType().Name + ")";
                return RecordReading.Unreadable;
            }
        }

        /// <summary>Nested lists deeper than this are not read: each level is a recursive call, so a record of nothing but nested lists could end the process with a stack overflow.</summary>
        internal const int MaxValueDepth = 64;

        /// <summary>
        /// The most events, listens, attributes, values and detected objects one record can hold. A value in memory is many times the size of
        /// its byte on the wire, so the bytes left alone do not bound what a count asks for; this does.
        /// </summary>
        internal const int MaxItemsPerRecord = 1 << 20;

        // The fewest bytes one item takes on the wire; a count is checked against the bytes left at this size per item.
        private const int MinEventBytes = 9;      // event index, argument count, detected flag
        private const int MinListenBytes = 17;    // handle, channel, four text flags, inactive flag, regex bitfield
        private const int MinMiscBytes = 8;       // key, value count
        private const int MinDetectedBytes = 140; // four text flags and the fixed numbers of a detected record
        private const int MinValueBytes = 1;      // the type byte

        /// <summary>What a read has used up: the nesting depth now and the items counted so far in the record.</summary>
        private sealed class DecodeLimits
        {
            public int Depth;
            public int Items;
        }

        /// <summary>
        /// A count read from the bytes must fit in the bytes left at <paramref name="minBytesEach"/> per item, and, when the items are counted
        /// against <paramref name="limits"/>, must keep the record's item total within <see cref="MaxItemsPerRecord"/>. Called before the
        /// array or list for the count is made, so a damaged length cannot ask for memory.
        /// </summary>
        private static void CheckCount(int count, BinaryReader r, int minBytesEach, DecodeLimits limits)
        {
            long left = r.BaseStream.Length - r.BaseStream.Position;
            if (count < 0 || (long)count * minBytesEach > left)
                throw new FormatException("a length is larger than the record");
            if (limits != null)
            {
                limits.Items += count;
                if (limits.Items > MaxItemsPerRecord || limits.Items < 0)
                    throw new FormatException("the record holds more items than a script can have saved");
            }
        }

        /// <summary>True when the value is of a kind <see cref="SavedMisc"/> can hold: nothing, text, a whole number, a decimal number or a flag.</summary>
        internal static bool CanHold(object value) =>
            value == null || value is string || value is int || value is long || value is float || value is double || value is bool;

        private static void WriteObject(BinaryWriter w, object v)
        {
            switch (v)
            {
                case null: w.Write((byte)0); break;
                case string t: w.Write((byte)1); w.Write(t); break;
                case int i: w.Write((byte)2); w.Write(i); break;
                case long l: w.Write((byte)3); w.Write(l); break;
                case float f: w.Write((byte)4); w.Write(f); break;
                case double d: w.Write((byte)5); w.Write(d); break;
                case bool b: w.Write((byte)6); w.Write(b); break;
                default: throw new ArgumentException("a value of type " + v.GetType().Name + " cannot be saved");
            }
        }

        private static object ReadObject(BinaryReader r)
        {
            switch (r.ReadByte())
            {
                case 0: return null;
                case 1: return r.ReadString();
                case 2: return r.ReadInt32();
                case 3: return r.ReadInt64();
                case 4: return r.ReadSingle();
                case 5: return r.ReadDouble();
                case 6: return r.ReadBoolean();
                default: throw new FormatException("an unknown attribute value type");
            }
        }

        private static void WriteVec(BinaryWriter w, Vector3 v) { w.Write(v.X); w.Write(v.Y); w.Write(v.Z); }

        private static Vector3 ReadVec(BinaryReader r) => new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());

        private static void WriteDetected(BinaryWriter w, DetectedRecord[] detected)
        {
            w.Write(detected != null);
            if (detected == null)
                return;
            w.Write(detected.Length);
            foreach (DetectedRecord d in detected)
            {
                WriteText(w, d.Key);
                WriteText(w, d.Name);
                WriteText(w, d.Owner);
                WriteText(w, d.Group);
                WriteVec(w, d.Position);
                w.Write(d.Rotation.X); w.Write(d.Rotation.Y); w.Write(d.Rotation.Z); w.Write(d.Rotation.W);
                WriteVec(w, d.Velocity);
                w.Write(d.LinkNumber);
                w.Write(d.Type);
                WriteVec(w, d.OffsetPos);
                w.Write(d.TouchFace);
                WriteVec(w, d.TouchUV);
                WriteVec(w, d.TouchST);
                WriteVec(w, d.TouchNormal);
                WriteVec(w, d.TouchBinormal);
                WriteVec(w, d.TouchPos);
                w.Write(d.Damage);
                w.Write(d.DamageType);
                w.Write(d.OriginalDamage);
            }
        }

        private static DetectedRecord[] ReadDetected(BinaryReader r, DecodeLimits limits)
        {
            if (!r.ReadBoolean())
                return null;
            int count = r.ReadInt32();
            CheckCount(count, r, MinDetectedBytes, limits);
            var list = new DetectedRecord[count];
            for (int i = 0; i < count; i++)
            {
                list[i] = new DetectedRecord
                {
                    Key = ReadText(r),
                    Name = ReadText(r),
                    Owner = ReadText(r),
                    Group = ReadText(r),
                    Position = ReadVec(r),
                    Rotation = new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
                    Velocity = ReadVec(r),
                    LinkNumber = r.ReadInt32(),
                    Type = r.ReadInt32(),
                    OffsetPos = ReadVec(r),
                    TouchFace = r.ReadInt32(),
                    TouchUV = ReadVec(r),
                    TouchST = ReadVec(r),
                    TouchNormal = ReadVec(r),
                    TouchBinormal = ReadVec(r),
                    TouchPos = ReadVec(r),
                    Damage = r.ReadSingle(),
                    DamageType = r.ReadInt32(),
                    OriginalDamage = r.ReadSingle(),
                };
            }
            return list;
        }

        private static void WriteText(BinaryWriter w, string text)
        {
            w.Write(text != null);
            if (text != null)
                w.Write(text);
        }

        private static string ReadText(BinaryReader r) => r.ReadBoolean() ? r.ReadString() : null;

        private static void WriteValues(BinaryWriter w, Value[] values)
        {
            w.Write(values?.Length ?? 0);
            if (values == null)
                return;
            foreach (Value v in values)
                WriteValue(w, v);
        }

        private static Value[] ReadValues(BinaryReader r, DecodeLimits limits)
        {
            int count = r.ReadInt32();
            CheckCount(count, r, MinValueBytes, limits);
            if (count == 0)
                return Array.Empty<Value>();
            var values = new Value[count];
            for (int i = 0; i < count; i++)
                values[i] = ReadValue(r, limits);
            return values;
        }

        private static void WriteValue(BinaryWriter w, Value v)
        {
            w.Write((byte)v.Type);
            switch (v.Type)
            {
                case Bindings.ValueType.Nil:
                    break;
                case Bindings.ValueType.Bool:
                case Bindings.ValueType.Int:
                    w.Write(v.I);
                    break;
                case Bindings.ValueType.Number:
                    w.Write(v.N);
                    break;
                case Bindings.ValueType.String:
                case Bindings.ValueType.Key:
                    WriteText(w, v.S);
                    break;
                case Bindings.ValueType.Vector:
                    w.Write(v.X); w.Write(v.Y); w.Write(v.Z);
                    break;
                case Bindings.ValueType.Rotation:
                    w.Write(v.X); w.Write(v.Y); w.Write(v.Z); w.Write(v.W);
                    break;
                case Bindings.ValueType.List:
                    WriteValues(w, v.Items);
                    break;
                default:
                    throw new ArgumentException("a value of type " + v.Type + " cannot be saved");
            }
        }

        private static Value ReadValue(BinaryReader r, DecodeLimits limits)
        {
            var type = (Bindings.ValueType)r.ReadByte();
            switch (type)
            {
                case Bindings.ValueType.Nil: return Value.Nil;
                case Bindings.ValueType.Bool: return new Value(type, r.ReadInt64());
                case Bindings.ValueType.Int: return Value.Int(r.ReadInt64());
                case Bindings.ValueType.Number: return Value.Num(r.ReadDouble());
                case Bindings.ValueType.String: return new Value(type, 0, 0, ReadText(r));
                case Bindings.ValueType.Key: return Value.Key(ReadText(r));
                case Bindings.ValueType.Vector: return Value.Vec(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                case Bindings.ValueType.Rotation: return Value.Rot(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                case Bindings.ValueType.List:
                    if (++limits.Depth > MaxValueDepth)
                        throw new FormatException("lists are nested deeper than a script can save");
                    Value list = Value.List(ReadValues(r, limits));
                    limits.Depth--;
                    return list;
                default: throw new FormatException("an unknown value type " + (int)type);
            }
        }
    }
}
