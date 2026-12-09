/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System;
using System.IO;
using System.Text;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace OpenSim.Framework.TrustedHypergrid;

/// <summary>
/// A region pass, decoded: the issuing grid's statement that the subject key may sign calls for that grid between
/// <see cref="NotBefore"/> and <see cref="NotAfter"/>.
/// </summary>
public sealed class RegionPass
{
    /// <summary>The issuing grid's Ed25519 public key (32 bytes). This, not the subject, is the caller's identity in the registry.</summary>
    public byte[] IssuerKey { get; init; }

    /// <summary>The Ed25519 public key (32 bytes) of the region the pass was issued to; the key that signs the calls.</summary>
    public byte[] SubjectKey { get; init; }

    public DateTime NotBefore { get; init; }
    public DateTime NotAfter { get; init; }

    /// <summary>The bytes the issuer signed (everything in the encoded pass before the signature).</summary>
    public byte[] SignedBytes { get; init; }

    /// <summary>The issuer's Ed25519 signature over <see cref="SignedBytes"/> (64 bytes).</summary>
    public byte[] Signature { get; init; }
}

/// <summary>
/// Region passes for Trusted Hypergrid format 2. A pass is encoded with the same length-prefixed rules as the call
/// signature (<see cref="HGSignatureEnvelope"/>), under its own domain tag so a signature made for one can never be read as
/// the other. Signed bytes: the strings <see cref="DomainTag"/> and <see cref="Version"/>, the issuer public key and the
/// subject public key (each as a length-prefixed byte string, 4-byte big-endian length), then <c>not_before</c> and
/// <c>not_after</c> as strings in the timestamp format of <see cref="HGSignatureEnvelope.TimestampFormat"/>. The encoded pass is
/// those bytes followed by the issuer's Ed25519 signature over them as one more length-prefixed byte string.
/// </summary>
public static class HGRegionPass
{
    /// <summary>Fixed first field of every pass; different from <see cref="HGSignatureEnvelope.DomainTagV2"/>.</summary>
    public const string DomainTag = "OpenSim-TrustedHG-Pass";

    /// <summary>The pass format version.</summary>
    public const string Version = "1";

    /// <summary>Longest lifetime a pass may have, at issue and at check.</summary>
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromHours(24);

    private const int KeyLength = 32;
    private const int SignatureLength = 64;
    private const int MaxFieldLength = 256;   // no field of a pass is longer; bounds what a decoder will read from the wire

    /// <summary>
    /// Issue a pass for <paramref name="subjectKey"/>, valid from <paramref name="notBeforeUtc"/> (whole seconds) for
    /// <paramref name="lifetime"/>. Refuses a lifetime that is not greater than zero (and at least one whole second) or is more than
    /// <see cref="MaxLifetime"/>, and a subject key that is not 32 bytes.
    /// </summary>
    public static byte[] Issue(GridKeypair issuer, byte[] subjectKey, DateTime notBeforeUtc, TimeSpan lifetime)
    {
        ArgumentNullException.ThrowIfNull(issuer);
        if (subjectKey == null || subjectKey.Length != KeyLength)
            throw new ArgumentException($"subject key must be {KeyLength} bytes", nameof(subjectKey));
        if (lifetime < TimeSpan.FromSeconds(1) || lifetime > MaxLifetime)
            throw new ArgumentOutOfRangeException(nameof(lifetime), lifetime, "a pass lives for at least one second and at most 24 hours");

        DateTime notBefore = Truncate(notBeforeUtc.ToUniversalTime());
        DateTime notAfter = notBefore.AddSeconds(Math.Floor(lifetime.TotalSeconds));

        using var ms = new MemoryStream(256);
        WriteString(ms, DomainTag);
        WriteString(ms, Version);
        WriteBytes(ms, issuer.PublicKey);
        WriteBytes(ms, subjectKey);
        WriteString(ms, HGSignatureEnvelope.FormatTimestamp(notBefore));
        WriteString(ms, HGSignatureEnvelope.FormatTimestamp(notAfter));
        byte[] signed = ms.ToArray();

        var signer = new Ed25519Signer();
        signer.Init(true, new Ed25519PrivateKeyParameters(issuer.PrivateKey, 0));
        signer.BlockUpdate(signed, 0, signed.Length);
        WriteBytes(ms, signer.GenerateSignature());
        return ms.ToArray();
    }

    /// <summary>
    /// Read the fields of an encoded pass. True only when the bytes are exactly one well-formed pass (right tag and version, two
    /// 32-byte keys, two parseable timestamps, a 64-byte signature, nothing left over). Says nothing about whether the pass is
    /// valid: see <see cref="TryValidate"/>.
    /// </summary>
    public static bool TryDecode(byte[] encoded, out RegionPass pass)
    {
        pass = null;
        if (encoded == null || encoded.Length == 0)
            return false;

        int pos = 0;
        if (!TryReadString(encoded, ref pos, out string tag) || tag != DomainTag
            || !TryReadString(encoded, ref pos, out string version) || version != Version
            || !TryReadBytes(encoded, ref pos, out byte[] issuerKey) || issuerKey.Length != KeyLength
            || !TryReadBytes(encoded, ref pos, out byte[] subjectKey) || subjectKey.Length != KeyLength
            || !TryReadString(encoded, ref pos, out string notBefore) || !HGSignatureEnvelope.TryParseTimestamp(notBefore, out DateTime nb)
            || !TryReadString(encoded, ref pos, out string notAfter) || !HGSignatureEnvelope.TryParseTimestamp(notAfter, out DateTime na))
            return false;

        int signedLength = pos;
        if (!TryReadBytes(encoded, ref pos, out byte[] signature) || signature.Length != SignatureLength || pos != encoded.Length)
            return false;

        pass = new RegionPass
        {
            IssuerKey = issuerKey,
            SubjectKey = subjectKey,
            NotBefore = nb,
            NotAfter = na,
            SignedBytes = encoded[..signedLength],
            Signature = signature,
        };
        return true;
    }

    /// <summary>
    /// The checks that depend only on the pass: the issuer's signature is valid, the pass is not longer than
    /// <see cref="MaxLifetime"/> (and ends after it starts), and <paramref name="nowUtc"/> is inside the window widened by the
    /// call-timestamp tolerance (<see cref="HGSignatureEnvelope.TimestampTolerance"/>). The caller still checks that the call was signed by
    /// <see cref="RegionPass.SubjectKey"/>.
    /// </summary>
    public static bool TryValidate(RegionPass pass, DateTime nowUtc, out string reason)
    {
        if (pass == null)
        {
            reason = "no pass";
            return false;
        }

        var verifier = new Ed25519Signer();
        verifier.Init(false, new Ed25519PublicKeyParameters(pass.IssuerKey, 0));
        verifier.BlockUpdate(pass.SignedBytes, 0, pass.SignedBytes.Length);
        if (!verifier.VerifySignature(pass.Signature))
        {
            reason = "the issuer signature on the pass does not verify";
            return false;
        }

        TimeSpan lifetime = pass.NotAfter - pass.NotBefore;
        if (lifetime <= TimeSpan.Zero || lifetime > MaxLifetime)
        {
            reason = "the pass lifetime is not between zero and 24 hours";
            return false;
        }

        DateTime now = nowUtc.ToUniversalTime();
        if (now < pass.NotBefore - HGSignatureEnvelope.TimestampTolerance)
        {
            reason = "the pass is not valid yet";
            return false;
        }
        if (now > pass.NotAfter + HGSignatureEnvelope.TimestampTolerance)
        {
            reason = "the pass has expired";
            return false;
        }

        reason = null;
        return true;
    }

    private static DateTime Truncate(DateTime t) => new(t.Ticks - (t.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);

    private static void WriteBytes(Stream s, byte[] value)
    {
        s.WriteByte((byte)(value.Length >> 24));
        s.WriteByte((byte)(value.Length >> 16));
        s.WriteByte((byte)(value.Length >> 8));
        s.WriteByte((byte)value.Length);
        s.Write(value, 0, value.Length);
    }

    private static void WriteString(Stream s, string value) => WriteBytes(s, Encoding.UTF8.GetBytes(value));

    private static bool TryReadBytes(byte[] data, ref int pos, out byte[] value)
    {
        value = null;
        if (data.Length - pos < 4)
            return false;
        int length = (data[pos] << 24) | (data[pos + 1] << 16) | (data[pos + 2] << 8) | data[pos + 3];
        if (length < 0 || length > MaxFieldLength || data.Length - pos - 4 < length)
            return false;
        value = data[(pos + 4)..(pos + 4 + length)];
        pos += 4 + length;
        return true;
    }

    private static bool TryReadString(byte[] data, ref int pos, out string value)
    {
        value = null;
        if (!TryReadBytes(data, ref pos, out byte[] bytes))
            return false;
        try
        {
            value = new UTF8Encoding(false, true).GetString(bytes);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
