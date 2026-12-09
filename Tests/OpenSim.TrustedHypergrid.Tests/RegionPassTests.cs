/*
 * Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using Nwc.XmlRpc;
using OpenMetaverse;
using OpenSim.Framework.ServiceAuth;
using OpenSim.Framework.TrustedHypergrid;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Xunit;

namespace OpenSim.TrustedHypergrid.Tests;

/// <summary>
/// Region passes: a grid's signed statement that a region key may sign calls for it for a short time. Covers the pass
/// encoding (with a fixed vector computed by an independent script), issuing, the checks the verifier makes, and that the
/// caller's identity for the registry is the issuing grid, never the region key.
/// </summary>
public class RegionPassTests : IDisposable
{
    private const string GridUri = "https://gatekeeper.example.org:8002/";
    private const string Method = "get_region";

    public void Dispose()
    {
        TrustedHypergridHooks.Lookup = null;
        GridTrustContext.Current = null;
    }

    private sealed class FakeRegistry : IGridTrustLookup, IGridTrustRecorder
    {
        public readonly Dictionary<string, int> Tiers = new();
        public readonly List<(string Uri, byte[] Key, string Fingerprint)> Recorded = new();

        public bool TryResolveByFingerprint(string keyFingerprint, out UUID id, out int tier)
        {
            bool hit = Tiers.TryGetValue(keyFingerprint, out tier);
            id = hit ? UUID.Random() : UUID.Zero;
            if (!hit)
                tier = GridTrustContext.TierOpen;
            return hit;
        }

        public void RecordPresentedKey(string homeUri, byte[] publicKey, string keyFingerprint, DateTime whenUtc)
            => Recorded.Add((homeUri, publicKey, keyFingerprint));
    }

    private static readonly DateTime Now = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    private static GridSignatureVerifier VerifierFor(FakeRegistry reg) => new(reg);

    /// <summary>A call signed by <paramref name="region"/> carrying <paramref name="pass"/>, as the far side receives it.</summary>
    private static Hashtable Call(GridKeypair region, byte[] pass, DateTime now, Hashtable parameters = null)
    {
        Hashtable p = parameters ?? new Hashtable { ["region_uuid"] = "6b3e0a4e-0a4f-4bb4-8a0e-5a1d3f9a0e11" };
        new GridSignatureSigner(region, GridUri, pass).SignInto(p, Method, now);
        return p;
    }

    private static GridTrustContext Verify(FakeRegistry reg, Hashtable received, DateTime now)
        => VerifierFor(reg).Verify(SignatureMaterial.FromHashtable(received), Method, received, now);

    private static FakeRegistry RegistryWith(GridKeypair issuer, int tier)
    {
        var reg = new FakeRegistry();
        reg.Tiers[issuer.Fingerprint] = tier;
        return reg;
    }

    // An independent encoder for passes the library refuses to issue (too long) or that are altered after signing.
    private static byte[] LenBytes(byte[] b) => new byte[] { (byte)(b.Length >> 24), (byte)(b.Length >> 16), (byte)(b.Length >> 8), (byte)b.Length }.Concat(b).ToArray();
    private static byte[] LenString(string s) => LenBytes(Encoding.UTF8.GetBytes(s));

    private static byte[] CraftPass(GridKeypair issuer, byte[] subject, string notBefore, string notAfter)
    {
        byte[] signed = LenString("OpenSim-TrustedHG-Pass").Concat(LenString("1")).Concat(LenBytes(issuer.PublicKey))
            .Concat(LenBytes(subject)).Concat(LenString(notBefore)).Concat(LenString(notAfter)).ToArray();
        var s = new Ed25519Signer();
        s.Init(true, new Ed25519PrivateKeyParameters(issuer.PrivateKey, 0));
        s.BlockUpdate(signed, 0, signed.Length);
        return signed.Concat(LenBytes(s.GenerateSignature())).ToArray();
    }

    private static string Iso(DateTime t) => HGSignatureEnvelope.FormatTimestamp(t);

    // ---- pass format and issuing ------------------------------------------------------------------

    [Fact]
    public void Pass_RoundTrip_DecodesToWhatWasIssued_AndValidates()
    {
        GridKeypair issuer = GridKeypair.Generate(), region = GridKeypair.Generate();

        byte[] encoded = issuer.IssuePass(region.PublicKey, Now, TimeSpan.FromHours(2));

        Assert.True(HGRegionPass.TryDecode(encoded, out RegionPass pass));
        Assert.Equal(issuer.PublicKey, pass.IssuerKey);
        Assert.Equal(region.PublicKey, pass.SubjectKey);
        Assert.Equal(Now, pass.NotBefore);
        Assert.Equal(Now.AddHours(2), pass.NotAfter);
        Assert.True(HGRegionPass.TryValidate(pass, Now, out string reason), reason);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-60)]
    [InlineData(86401)]
    public void Issue_RefusesALifetimeOutsideZeroToTwentyFourHours(int seconds)
    {
        GridKeypair issuer = GridKeypair.Generate(), region = GridKeypair.Generate();

        Assert.Throws<ArgumentOutOfRangeException>(() => issuer.IssuePass(region.PublicKey, Now, TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void Issue_AcceptsExactlyTwentyFourHours_AndOneSecond()
    {
        GridKeypair issuer = GridKeypair.Generate(), region = GridKeypair.Generate();

        Assert.NotNull(issuer.IssuePass(region.PublicKey, Now, TimeSpan.FromHours(24)));
        Assert.NotNull(issuer.IssuePass(region.PublicKey, Now, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void Issue_RefusesASubjectKeyThatIsNotThirtyTwoBytes()
    {
        GridKeypair issuer = GridKeypair.Generate();

        Assert.Throws<ArgumentException>(() => issuer.IssuePass(new byte[31], Now, TimeSpan.FromHours(1)));
        Assert.Throws<ArgumentException>(() => issuer.IssuePass(null, Now, TimeSpan.FromHours(1)));
    }

    // Computed once by an independent script (cryptography package, not this code); the same values are in DESIGN section 5.
    private const string VectorIssuerPublicHex = "03a107bff3ce10be1d70dd18e74bc09967e4d6309ba50d5f1ddc8664125531b8";
    private const string VectorSubjectPublicHex = "29acbae141bccaf0b22e1a94d34d0bc7361e526d0bfe12c89794bc9322966dd7";
    private const string VectorSignedHex =
        "000000164f70656e53696d2d5472757374656448472d5061737300000001310000002003a107bff3ce10be1d70dd18e74bc09967e4d6309ba50d5f1ddc8664125531b8"
        + "0000002029acbae141bccaf0b22e1a94d34d0bc7361e526d0bfe12c89794bc9322966dd700000014323032362d30312d30325430333a30303a30305a"
        + "00000014323032362d30312d30325431353a30303a30305a";
    private const string VectorSignatureHex =
        "9998e12d59614c6753f82c8488004a37b9aaef28c25a4d41b5a4d83c4c190fc355c99aa15470ddc53f27ce2c69f02ee66270d62e22ce61ab4f719c602edaeb00";

    [Fact]
    public void FixedVector_PassBytesAndSignature_AreExact()
    {
        GridKeypair issuer = GridKeypair.FromPrivateKey(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());
        GridKeypair subject = GridKeypair.FromPrivateKey(Enumerable.Range(32, 32).Select(i => (byte)i).ToArray());
        Assert.Equal(VectorIssuerPublicHex, Convert.ToHexString(issuer.PublicKey).ToLowerInvariant());
        Assert.Equal(VectorSubjectPublicHex, Convert.ToHexString(subject.PublicKey).ToLowerInvariant());

        byte[] encoded = issuer.IssuePass(subject.PublicKey, new DateTime(2026, 1, 2, 3, 0, 0, DateTimeKind.Utc), TimeSpan.FromHours(12));

        Assert.Equal(VectorSignedHex + "00000040" + VectorSignatureHex, Convert.ToHexString(encoded).ToLowerInvariant());
        Assert.True(HGRegionPass.TryDecode(encoded, out RegionPass pass));
        Assert.Equal(VectorSignedHex, Convert.ToHexString(pass.SignedBytes).ToLowerInvariant());
        Assert.Equal(VectorSignatureHex, Convert.ToHexString(pass.Signature).ToLowerInvariant());
    }

    [Fact]
    public void Decode_RefusesTruncatedOrExtendedOrEmptyInput()
    {
        GridKeypair issuer = GridKeypair.Generate(), region = GridKeypair.Generate();
        byte[] encoded = issuer.IssuePass(region.PublicKey, Now, TimeSpan.FromHours(1));

        Assert.False(HGRegionPass.TryDecode(null, out _));
        Assert.False(HGRegionPass.TryDecode(Array.Empty<byte>(), out _));
        Assert.False(HGRegionPass.TryDecode(encoded.Take(encoded.Length - 1).ToArray(), out _));
        Assert.False(HGRegionPass.TryDecode(encoded.Concat(new byte[] { 0 }).ToArray(), out _));
        Assert.False(HGRegionPass.TryDecode(encoded.Take(10).ToArray(), out _));
    }

    // ---- a call that carries a pass -----------------------------------------------------------------

    [Fact]
    public void CallWithAPass_Verifies_AndTheTierComesFromTheIssuer()
    {
        GridKeypair issuer = GridKeypair.Generate(), region = GridKeypair.Generate();
        byte[] pass = issuer.IssuePass(region.PublicKey, Now, TimeSpan.FromHours(1));
        FakeRegistry reg = RegistryWith(issuer, GridTrustContext.TierTrusted);

        GridTrustContext ctx = Verify(reg, Call(region, pass, Now), Now);

        Assert.Equal(VerificationOutcome.Verified, ctx.Outcome);
        Assert.Equal(GridTrustContext.TierTrusted, ctx.Tier);
        Assert.NotEqual(UUID.Zero, ctx.GridId);
    }

    [Fact]
    public void CallWithAPass_IsNeverResolvedByTheRegionKey()
    {
        GridKeypair issuer = GridKeypair.Generate(), region = GridKeypair.Generate();
        byte[] pass = issuer.IssuePass(region.PublicKey, Now, TimeSpan.FromHours(1));
        var reg = new FakeRegistry();
        reg.Tiers[region.Fingerprint] = GridTrustContext.TierTrusted;   // only the region key is registered

        GridTrustContext ctx = Verify(reg, Call(region, pass, Now), Now);

        Assert.Equal(VerificationOutcome.Verified, ctx.Outcome);
        Assert.Equal(GridTrustContext.TierOpen, ctx.Tier);
        Assert.Equal(UUID.Zero, ctx.GridId);
    }

    [Fact]
    public void CallWithAPass_FromABlockedIssuer_IsRefusedByTheAuthenticator()
    {
        GridKeypair issuer = GridKeypair.Generate(), region = GridKeypair.Generate();
        byte[] pass = issuer.IssuePass(region.PublicKey, Now, TimeSpan.FromHours(1));
        FakeRegistry reg = RegistryWith(issuer, GridTrustContext.TierBlocked);

        GridTrustContext ctx = Verify(reg, Call(region, pass, Now), Now);

        Assert.Equal(GridTrustContext.TierBlocked, ctx.Tier);
        using (GridTrustContext.Enter(ctx))
        {
            Assert.False(new TrustedGridAuthentication().Authenticate(new NameValueCollection(), (k, v) => { }, out HttpStatusCode code));
            Assert.Equal(HttpStatusCode.Forbidden, code);
        }
    }

    [Fact]
    public void FirstContactThroughAPass_RecordsTheIssuer_NotTheRegionKey()
    {
        GridKeypair issuer = GridKeypair.Generate(), region = GridKeypair.Generate();
        byte[] pass = issuer.IssuePass(region.PublicKey, DateTime.UtcNow, TimeSpan.FromHours(1));
        var reg = new FakeRegistry();
        TrustedHypergridHooks.Lookup = reg;
        Hashtable received = Call(region, pass, DateTime.UtcNow);
        GridTrustContext ctx = VerifierFor(reg).Verify(SignatureMaterial.FromHashtable(received), Method, received, DateTime.UtcNow);
        Assert.Equal(VerificationOutcome.Verified, ctx.Outcome);

        TrustedHypergridHooks.RecordFirstContact(received, ctx);

        var recorded = Assert.Single(reg.Recorded);
        Assert.Equal(GridUri, recorded.Uri);
        Assert.Equal(issuer.PublicKey, recorded.Key);
        Assert.Equal(issuer.Fingerprint, recorded.Fingerprint);
        Assert.NotEqual(region.Fingerprint, recorded.Fingerprint);
    }

    [Fact]
    public void ACallWithoutAPass_IsRecordedUnderItsOwnKey_AsBefore()
    {
        GridKeypair grid = GridKeypair.Generate();
        var reg = new FakeRegistry();
        TrustedHypergridHooks.Lookup = reg;
        Hashtable received = new() { ["region_name"] = "Example Region" };
        new GridSignatureSigner(grid, GridUri).SignInto(received, Method, DateTime.UtcNow);
        GridTrustContext ctx = VerifierFor(reg).Verify(SignatureMaterial.FromHashtable(received), Method, received, DateTime.UtcNow);

        TrustedHypergridHooks.RecordFirstContact(received, ctx);

        Assert.Equal(grid.Fingerprint, Assert.Single(reg.Recorded).Fingerprint);
    }

    [Fact]
    public void PassTamper_AByteOfTheIssuerSignature_ClassifiesOpen()
    {
        GridKeypair issuer = GridKeypair.Generate(), region = GridKeypair.Generate();
        byte[] pass = issuer.IssuePass(region.PublicKey, Now, TimeSpan.FromHours(1));
        pass[^1] ^= 0x01;

        GridTrustContext ctx = Verify(RegistryWith(issuer, GridTrustContext.TierTrusted), Call(region, pass, Now), Now);

        Assert.Equal(VerificationOutcome.Unverified, ctx.Outcome);
        Assert.Equal(GridTrustContext.TierOpen, ctx.Tier);
    }

    [Fact]
    public void PassTamper_ASignedField_ClassifiesOpen()
    {
        GridKeypair issuer = GridKeypair.Generate(), region = GridKeypair.Generate();
        byte[] pass = issuer.IssuePass(region.PublicKey, Now, TimeSpan.FromHours(1));
        pass[30] ^= 0x01;   // inside the issuer key

        GridTrustContext ctx = Verify(RegistryWith(issuer, GridTrustContext.TierTrusted), Call(region, pass, Now), Now);

        Assert.Equal(VerificationOutcome.Unverified, ctx.Outcome);
    }

    [Fact]
    public void ARegionCannotMintItsOwnPass_ForAnIssuerItIsNot()
    {
        GridKeypair issuer = GridKeypair.Generate(), region = GridKeypair.Generate();
        // Signed by the region's own key but naming the real issuer's key as the issuer.
        byte[] signed = LenString("OpenSim-TrustedHG-Pass").Concat(LenString("1")).Concat(LenBytes(issuer.PublicKey))
            .Concat(LenBytes(region.PublicKey)).Concat(LenString(Iso(Now))).Concat(LenString(Iso(Now.AddHours(1)))).ToArray();
        var s = new Ed25519Signer();
        s.Init(true, new Ed25519PrivateKeyParameters(region.PrivateKey, 0));
        s.BlockUpdate(signed, 0, signed.Length);
        byte[] forged = signed.Concat(LenBytes(s.GenerateSignature())).ToArray();

        GridTrustContext ctx = Verify(RegistryWith(issuer, GridTrustContext.TierTrusted), Call(region, forged, Now), Now);

        Assert.Equal(VerificationOutcome.Unverified, ctx.Outcome);
        Assert.Equal(GridTrustContext.TierOpen, ctx.Tier);
    }

    [Fact]
    public void AnExpiredPass_ClassifiesOpen()
    {
        GridKeypair issuer = GridKeypair.Generate(), region = GridKeypair.Generate();
        byte[] pass = issuer.IssuePass(region.PublicKey, Now.AddHours(-2), TimeSpan.FromHours(1));

        GridTrustContext ctx = Verify(RegistryWith(issuer, GridTrustContext.TierTrusted), Call(region, pass, Now), Now);

        Assert.Equal(VerificationOutcome.Unverified, ctx.Outcome);
        Assert.Equal(GridTrustContext.TierOpen, ctx.Tier);
    }

    [Fact]
    public void ANotYetValidPass_ClassifiesOpen()
    {
        GridKeypair issuer = GridKeypair.Generate(), region = GridKeypair.Generate();
        byte[] pass = issuer.IssuePass(region.PublicKey, Now.AddHours(1), TimeSpan.FromHours(1));

        GridTrustContext ctx = Verify(RegistryWith(issuer, GridTrustContext.TierTrusted), Call(region, pass, Now), Now);

        Assert.Equal(VerificationOutcome.Unverified, ctx.Outcome);
    }

    [Fact]
    public void APassJustOutsideItsWindow_IsAcceptedWithinTheClockTolerance_AndNotBeyondIt()
    {
        GridKeypair issuer = GridKeypair.Generate(), region = GridKeypair.Generate();
        FakeRegistry reg = RegistryWith(issuer, GridTrustContext.TierTrusted);
        byte[] expiredBy100 = issuer.IssuePass(region.PublicKey, Now.AddSeconds(-3700), TimeSpan.FromHours(1));
        byte[] expiredBy400 = issuer.IssuePass(region.PublicKey, Now.AddSeconds(-4000), TimeSpan.FromHours(1));
        byte[] startsIn100 = issuer.IssuePass(region.PublicKey, Now.AddSeconds(100), TimeSpan.FromHours(1));
        byte[] startsIn400 = issuer.IssuePass(region.PublicKey, Now.AddSeconds(400), TimeSpan.FromHours(1));

        Assert.Equal(VerificationOutcome.Verified, Verify(reg, Call(region, expiredBy100, Now), Now).Outcome);
        Assert.Equal(VerificationOutcome.Unverified, Verify(reg, Call(region, expiredBy400, Now), Now).Outcome);
        Assert.Equal(VerificationOutcome.Verified, Verify(reg, Call(region, startsIn100, Now), Now).Outcome);
        Assert.Equal(VerificationOutcome.Unverified, Verify(reg, Call(region, startsIn400, Now), Now).Outcome);
    }

    [Fact]
    public void APassLongerThanTwentyFourHours_ClassifiesOpen_EvenWithAValidIssuerSignature()
    {
        GridKeypair issuer = GridKeypair.Generate(), region = GridKeypair.Generate();
        byte[] pass = CraftPass(issuer, region.PublicKey, Iso(Now.AddHours(-1)), Iso(Now.AddHours(24).AddSeconds(1)));
        Assert.True(HGRegionPass.TryDecode(pass, out _));   // well formed and correctly signed; only the length is wrong

        GridTrustContext ctx = Verify(RegistryWith(issuer, GridTrustContext.TierTrusted), Call(region, pass, Now), Now);

        Assert.Equal(VerificationOutcome.Unverified, ctx.Outcome);
        Assert.Equal(GridTrustContext.TierOpen, ctx.Tier);
    }

    [Fact]
    public void APassWithNoLength_NotAfterBeforeNotBefore_ClassifiesOpen()
    {
        GridKeypair issuer = GridKeypair.Generate(), region = GridKeypair.Generate();
        byte[] pass = CraftPass(issuer, region.PublicKey, Iso(Now.AddHours(1)), Iso(Now.AddHours(-1)));

        Assert.Equal(VerificationOutcome.Unverified,
            Verify(RegistryWith(issuer, GridTrustContext.TierTrusted), Call(region, pass, Now), Now).Outcome);
    }

    [Fact]
    public void ASubjectKeyThatIsNotTheCallsKey_ClassifiesOpen()
    {
        GridKeypair issuer = GridKeypair.Generate(), region = GridKeypair.Generate(), other = GridKeypair.Generate();
        byte[] passForOther = issuer.IssuePass(other.PublicKey, Now, TimeSpan.FromHours(1));

        // The region signs and sends a pass that was issued to someone else.
        GridTrustContext ctx = Verify(RegistryWith(issuer, GridTrustContext.TierTrusted), Call(region, passForOther, Now), Now);

        Assert.Equal(VerificationOutcome.Unverified, ctx.Outcome);
        Assert.Equal(GridTrustContext.TierOpen, ctx.Tier);
    }

    [Fact]
    public void APassSwappedForAnotherValidPassOfAnotherSubject_ClassifiesOpen()
    {
        GridKeypair issuer = GridKeypair.Generate(), regionA = GridKeypair.Generate(), regionB = GridKeypair.Generate();
        byte[] passA = issuer.IssuePass(regionA.PublicKey, Now, TimeSpan.FromHours(1));
        byte[] passB = issuer.IssuePass(regionB.PublicKey, Now, TimeSpan.FromHours(1));
        FakeRegistry reg = RegistryWith(issuer, GridTrustContext.TierTrusted);
        Assert.Equal(VerificationOutcome.Verified, Verify(reg, Call(regionA, passA, Now), Now).Outcome);

        // Region A's signed call with region B's pass swapped in on the wire.
        Hashtable swapped = Call(regionA, passA, Now);
        swapped["tg_pass"] = Convert.ToBase64String(passB);
        Assert.Equal(VerificationOutcome.Unverified, Verify(reg, swapped, Now).Outcome);

        // Region B's key and pass put on region A's signed call: the subject matches the pass, the call signature does not.
        Hashtable both = Call(regionA, passA, Now);
        both["tg_pass"] = Convert.ToBase64String(passB);
        both["tg_key"] = Convert.ToBase64String(regionB.PublicKey);
        Assert.Equal(VerificationOutcome.Unverified, Verify(reg, both, Now).Outcome);
    }

    [Fact]
    public void ThePassIsPartOfWhatTheCallSigns_SoAnotherValidPassForTheSameSubjectChangesTheSignature()
    {
        GridKeypair issuer = GridKeypair.Generate(), region = GridKeypair.Generate();
        byte[] first = issuer.IssuePass(region.PublicKey, Now, TimeSpan.FromHours(1));
        byte[] second = issuer.IssuePass(region.PublicKey, Now, TimeSpan.FromHours(2));
        FakeRegistry reg = RegistryWith(issuer, GridTrustContext.TierTrusted);

        Hashtable received = Call(region, first, Now);
        received["tg_pass"] = Convert.ToBase64String(second);   // valid, same subject, different pass

        Assert.Equal(VerificationOutcome.Unverified, Verify(reg, received, Now).Outcome);
    }

    [Fact]
    public void TgPassOnACallThatIsNotFormatTwo_ClassifiesOpen()
    {
        GridKeypair issuer = GridKeypair.Generate(), region = GridKeypair.Generate();
        byte[] pass = issuer.IssuePass(region.PublicKey, Now, TimeSpan.FromHours(1));
        Hashtable received = Call(region, pass, Now);
        received.Remove("tg_ver");   // what a format 1 caller looks like on the wire

        GridTrustContext ctx = Verify(RegistryWith(issuer, GridTrustContext.TierTrusted), received, Now);

        Assert.Equal(VerificationOutcome.Unverified, ctx.Outcome);
        Assert.Equal(GridTrustContext.TierOpen, ctx.Tier);
    }

    [Theory]
    [InlineData("not base64 !!")]
    [InlineData("AAAA")]
    public void AGarbagePass_ClassifiesOpen_AndDoesNotThrow(string garbage)
    {
        GridKeypair issuer = GridKeypair.Generate(), region = GridKeypair.Generate();
        Hashtable received = Call(region, issuer.IssuePass(region.PublicKey, Now, TimeSpan.FromHours(1)), Now);
        received["tg_pass"] = garbage;

        GridTrustContext ctx = Verify(RegistryWith(issuer, GridTrustContext.TierTrusted), received, Now);

        Assert.Equal(VerificationOutcome.Unverified, ctx.Outcome);
        Assert.Equal(GridTrustContext.TierOpen, ctx.Tier);
    }

    [Fact]
    public void ACallWithoutAPass_EncodesExactlyAsBefore_AndAPassAddsOneEntry()
    {
        GridKeypair issuer = GridKeypair.Generate(), region = GridKeypair.Generate();
        string passText = Convert.ToBase64String(issuer.IssuePass(region.PublicKey, Now, TimeSpan.FromHours(1)));

        Assert.True(HGSignatureEnvelope.TryBuildCanonicalPayloadV2("m", "t", "n", null, GridUri, out byte[] before));
        Assert.True(HGSignatureEnvelope.TryBuildCanonicalPayloadV2("m", "t", "n", null, GridUri, null, out byte[] noPass));
        Assert.True(HGSignatureEnvelope.TryBuildCanonicalPayloadV2("m", "t", "n", null, GridUri, passText, out byte[] withPass));

        Assert.Equal(before, noPass);
        Assert.NotEqual(before, withPass);
        // Entry count 1 (tg_uri) becomes 2 (tg_pass, tg_uri), and the pass text is inside the signed bytes.
        string hex = Convert.ToHexString(withPass);
        Assert.Contains(Convert.ToHexString(Encoding.UTF8.GetBytes(passText)), hex);
        Assert.Contains("48" + "00000002" + "00000007" + Convert.ToHexString(Encoding.UTF8.GetBytes("tg_pass")), hex);
    }

    // ---- through the real XML-RPC writer and parser -------------------------------------------------

    [Fact]
    public void ACallWithAPass_AfterTheXmlRpcWire_StillVerifies_AndResolvesTheIssuer()
    {
        GridKeypair issuer = GridKeypair.Generate(), region = GridKeypair.Generate();
        DateTime now = DateTime.UtcNow;
        byte[] pass = issuer.IssuePass(region.PublicKey, now, TimeSpan.FromHours(1));
        Hashtable p = new() { ["region_uuid"] = "6b3e0a4e-0a4f-4bb4-8a0e-5a1d3f9a0e11", ["agent_id"] = "", ["position"] = new ArrayList { 1, 2.5d } };
        new GridSignatureSigner(region, GridUri, pass).SignInto(p, Method, now);

        string wire = new XmlRpcRequest(Method, new ArrayList { p }).ToString();
        using var reader = new StringReader(wire);
        var request = (XmlRpcRequest)new XmlRpcRequestDeserializer().Deserialize(reader);
        var received = (Hashtable)request.Params[0];

        Assert.Equal(Convert.ToBase64String(pass), received["tg_pass"]);
        GridTrustContext ctx = Verify(RegistryWith(issuer, GridTrustContext.TierTrusted), received, now);
        Assert.Equal(VerificationOutcome.Verified, ctx.Outcome);
        Assert.Equal(GridTrustContext.TierTrusted, ctx.Tier);

        received["region_uuid"] = "changed";
        Assert.Equal(VerificationOutcome.Unverified, Verify(RegistryWith(issuer, GridTrustContext.TierTrusted), received, now).Outcome);
    }
}
