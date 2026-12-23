using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace GameCult.Valhalla
{
    /// <summary>
    /// Recorded per-tick command frame stored inside <see cref="ValhallaReplayEnvelope"/>.
    /// </summary>
    public readonly struct ReplayCommandFrame : IEquatable<ReplayCommandFrame>
    {
        private readonly byte[]? _payload;

        /// <summary>1-based simulation tick index when the command was recorded.</summary>
        public long Tick { get; }

        /// <summary>0-based contender slot identifier.</summary>
        public int SlotId { get; }

        /// <summary>Opaque serialized command payload bytes.</summary>
        public byte[] Payload => _payload ?? Array.Empty<byte>();

        /// <summary>
        /// Initializes a <see cref="ReplayCommandFrame"/>.
        /// </summary>
        public ReplayCommandFrame(long tick, int slotId, byte[] payload)
        {
            Tick = tick;
            SlotId = slotId;
            if (payload != null && payload.Length > 0)
            {
                var clone = new byte[payload.Length];
                Buffer.BlockCopy(payload, 0, clone, 0, payload.Length);
                _payload = clone;
            }
            else
            {
                _payload = Array.Empty<byte>();
            }
        }

        /// <inheritdoc />
        public bool Equals(ReplayCommandFrame other)
        {
            if (Tick != other.Tick || SlotId != other.SlotId) return false;
            byte[] a = Payload;
            byte[] b = other.Payload;
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i]) return false;
            }
            return true;
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is ReplayCommandFrame other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(Tick);
            hc.Add(SlotId);
            byte[] p = Payload;
            hc.Add(p.Length);
            for (int i = 0; i < p.Length; i++)
            {
                hc.Add(p[i]);
            }
            return hc.ToHashCode();
        }
    }

    /// <summary>
    /// Recorded per-tick state digest stored inside <see cref="ValhallaReplayEnvelope"/>.
    /// </summary>
    public readonly struct ReplayDigestFrame : IEquatable<ReplayDigestFrame>
    {
        /// <summary>1-based simulation tick index.</summary>
        public long Tick { get; }

        /// <summary>64-bit deterministic state digest at <see cref="Tick"/>.</summary>
        public ulong Digest { get; }

        /// <summary>
        /// Initializes a <see cref="ReplayDigestFrame"/>.
        /// </summary>
        public ReplayDigestFrame(long tick, ulong digest)
        {
            Tick = tick;
            Digest = digest;
        }

        /// <inheritdoc />
        public bool Equals(ReplayDigestFrame other) => Tick == other.Tick && Digest == other.Digest;

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is ReplayDigestFrame other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode() => HashCode.Combine(Tick, Digest);

        /// <summary>Equality operator.</summary>
        public static bool operator ==(ReplayDigestFrame left, ReplayDigestFrame right) => left.Equals(right);

        /// <summary>Inequality operator.</summary>
        public static bool operator !=(ReplayDigestFrame left, ReplayDigestFrame right) => !left.Equals(right);
    }

    /// <summary>
    /// Immutable deterministic replay envelope with versioned binary serialization.
    /// </summary>
    public sealed class ValhallaReplayEnvelope
    {
        /// <summary>Binary format magic bytes (<c>"VHLR"</c> little-endian).</summary>
        public const uint BinaryMagic = 0x524C4856u;

        /// <summary>Current binary envelope format version.</summary>
        public const int FormatVersion = 1;

        /// <summary>Verse identifier.</summary>
        public string VerseId { get; }

        /// <summary>Verse rules revision.</summary>
        public int VerseRev { get; }

        /// <summary>Simulation engine code revision.</summary>
        public string CodeRev { get; }

        /// <summary>Scenario/catalog revision.</summary>
        public string CatalogRev { get; }

        /// <summary>Scenario identifier.</summary>
        public string ScenarioId { get; }

        /// <summary>Deterministic simulation seed.</summary>
        public int Seed { get; }

        /// <summary>Host determinism class identifier.</summary>
        public string HostClass { get; }

        /// <summary>Fixed simulation step duration in seconds.</summary>
        public double FixedDt { get; }

        /// <summary>Submission content hashes per contender slot.</summary>
        public IReadOnlyList<string> SubmissionHashes { get; }

        /// <summary>Recorded per-tick command frames.</summary>
        public IReadOnlyList<ReplayCommandFrame> CommandFrames { get; }

        /// <summary>Recorded per-tick state digest frames.</summary>
        public IReadOnlyList<ReplayDigestFrame> DigestFrames { get; }

        /// <summary>Final 64-bit state digest at match end.</summary>
        public ulong FinalDigest { get; }

        /// <summary>
        /// Initializes an immutable <see cref="ValhallaReplayEnvelope"/>.
        /// </summary>
        public ValhallaReplayEnvelope(
            string verseId,
            int verseRev,
            string codeRev,
            string catalogRev,
            string scenarioId,
            int seed,
            string hostClass,
            double fixedDt,
            IReadOnlyList<string> submissionHashes,
            IReadOnlyList<ReplayCommandFrame> commandFrames,
            IReadOnlyList<ReplayDigestFrame> digestFrames,
            ulong finalDigest)
        {
            VerseId = verseId ?? throw new ArgumentNullException(nameof(verseId));
            VerseRev = verseRev;
            CodeRev = codeRev ?? string.Empty;
            CatalogRev = catalogRev ?? string.Empty;
            ScenarioId = scenarioId ?? throw new ArgumentNullException(nameof(scenarioId));
            Seed = seed;
            HostClass = hostClass ?? throw new ArgumentNullException(nameof(hostClass));
            FixedDt = fixedDt;

            if (submissionHashes == null) throw new ArgumentNullException(nameof(submissionHashes));
            if (commandFrames == null) throw new ArgumentNullException(nameof(commandFrames));
            if (digestFrames == null) throw new ArgumentNullException(nameof(digestFrames));

            var subCopy = new string[submissionHashes.Count];
            for (int i = 0; i < subCopy.Length; i++)
            {
                subCopy[i] = submissionHashes[i] ?? string.Empty;
            }
            SubmissionHashes = subCopy;

            var cmdCopy = new ReplayCommandFrame[commandFrames.Count];
            for (int i = 0; i < cmdCopy.Length; i++)
            {
                cmdCopy[i] = commandFrames[i];
            }
            CommandFrames = cmdCopy;

            var digCopy = new ReplayDigestFrame[digestFrames.Count];
            for (int i = 0; i < digCopy.Length; i++)
            {
                digCopy[i] = digestFrames[i];
            }
            DigestFrames = digCopy;

            FinalDigest = finalDigest;
        }

        /// <summary>
        /// Serializes this replay envelope in deterministic binary format to <paramref name="stream"/>.
        /// </summary>
        public void Write(Stream stream)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
            Write(writer);
        }

        /// <summary>
        /// Serializes this replay envelope in deterministic binary format to <paramref name="writer"/>.
        /// </summary>
        public void Write(BinaryWriter writer)
        {
            if (writer == null) throw new ArgumentNullException(nameof(writer));

            writer.Write(BinaryMagic);
            writer.Write(FormatVersion);
            writer.Write(VerseId);
            writer.Write(VerseRev);
            writer.Write(CodeRev);
            writer.Write(CatalogRev);
            writer.Write(ScenarioId);
            writer.Write(Seed);
            writer.Write(HostClass);
            writer.Write(FixedDt);

            writer.Write(SubmissionHashes.Count);
            for (int i = 0; i < SubmissionHashes.Count; i++)
            {
                writer.Write(SubmissionHashes[i]);
            }

            writer.Write(CommandFrames.Count);
            for (int i = 0; i < CommandFrames.Count; i++)
            {
                ReplayCommandFrame cf = CommandFrames[i];
                writer.Write(cf.Tick);
                writer.Write(cf.SlotId);
                byte[] payload = cf.Payload;
                writer.Write(payload.Length);
                if (payload.Length > 0)
                {
                    writer.Write(payload);
                }
            }

            writer.Write(DigestFrames.Count);
            for (int i = 0; i < DigestFrames.Count; i++)
            {
                ReplayDigestFrame df = DigestFrames[i];
                writer.Write(df.Tick);
                writer.Write(df.Digest);
            }

            writer.Write(FinalDigest);
        }

        /// <summary>
        /// Serializes this replay envelope to a byte array.
        /// </summary>
        public byte[] ToBytes()
        {
            using var ms = new MemoryStream();
            Write(ms);
            return ms.ToArray();
        }

        /// <summary>
        /// Reads a <see cref="ValhallaReplayEnvelope"/> from <paramref name="stream"/>.
        /// </summary>
        public static ValhallaReplayEnvelope Read(Stream stream)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            return Read(reader);
        }

        /// <summary>
        /// Reads a <see cref="ValhallaReplayEnvelope"/> from <paramref name="bytes"/>.
        /// </summary>
        public static ValhallaReplayEnvelope Read(byte[] bytes)
        {
            if (bytes == null) throw new ArgumentNullException(nameof(bytes));
            using var ms = new MemoryStream(bytes, writable: false);
            return Read(ms);
        }

        /// <summary>
        /// Reads a <see cref="ValhallaReplayEnvelope"/> from <paramref name="reader"/>.
        /// </summary>
        public static ValhallaReplayEnvelope Read(BinaryReader reader)
        {
            if (reader == null) throw new ArgumentNullException(nameof(reader));

            uint magic = reader.ReadUInt32();
            if (magic != BinaryMagic)
            {
                throw new InvalidDataException($"Invalid ValhallaReplayEnvelope magic 0x{magic:X8}.");
            }

            int version = reader.ReadInt32();
            if (version != FormatVersion)
            {
                throw new InvalidDataException($"Unsupported ValhallaReplayEnvelope version {version}.");
            }

            string verseId = reader.ReadString();
            int verseRev = reader.ReadInt32();
            string codeRev = reader.ReadString();
            string catalogRev = reader.ReadString();
            string scenarioId = reader.ReadString();
            int seed = reader.ReadInt32();
            string hostClass = reader.ReadString();
            double fixedDt = reader.ReadDouble();

            int subCount = reader.ReadInt32();
            if (subCount < 0) throw new InvalidDataException("Negative submission hash count.");
            var subs = new string[subCount];
            for (int i = 0; i < subCount; i++)
            {
                subs[i] = reader.ReadString();
            }

            int cmdCount = reader.ReadInt32();
            if (cmdCount < 0) throw new InvalidDataException("Negative command frame count.");
            var cmds = new ReplayCommandFrame[cmdCount];
            for (int i = 0; i < cmdCount; i++)
            {
                long tick = reader.ReadInt64();
                int slotId = reader.ReadInt32();
                int payloadLen = reader.ReadInt32();
                if (payloadLen < 0) throw new InvalidDataException("Negative command payload length.");
                byte[] payload = payloadLen > 0 ? reader.ReadBytes(payloadLen) : Array.Empty<byte>();
                if (payload.Length != payloadLen)
                {
                    throw new EndOfStreamException("Unexpected end of stream reading replay command payload.");
                }
                cmds[i] = new ReplayCommandFrame(tick, slotId, payload);
            }

            int digCount = reader.ReadInt32();
            if (digCount < 0) throw new InvalidDataException("Negative digest frame count.");
            var digs = new ReplayDigestFrame[digCount];
            for (int i = 0; i < digCount; i++)
            {
                long tick = reader.ReadInt64();
                ulong digest = reader.ReadUInt64();
                digs[i] = new ReplayDigestFrame(tick, digest);
            }

            ulong finalDigest = reader.ReadUInt64();

            return new ValhallaReplayEnvelope(
                verseId,
                verseRev,
                codeRev,
                catalogRev,
                scenarioId,
                seed,
                hostClass,
                fixedDt,
                subs,
                cmds,
                digs,
                finalDigest);
        }
    }

    /// <summary>
    /// Outcome classification of <see cref="ValhallaReplayVerifier.Verify"/>.
    /// </summary>
    public enum ReplayVerifyStatus
    {
        /// <summary>All tick digests and final digest matched.</summary>
        Match = 0,

        /// <summary>Refused verification because <c>HostClass</c> differed.</summary>
        HostClassMismatch = 1,

        /// <summary>Tick digest or final digest diverged.</summary>
        Diverged = 2
    }

    /// <summary>
    /// Verification result produced by <see cref="ValhallaReplayVerifier"/>.
    /// </summary>
    public readonly struct ReplayVerifyResult : IEquatable<ReplayVerifyResult>
    {
        /// <summary>Verification status.</summary>
        public ReplayVerifyStatus Status { get; }

        /// <summary>True when <see cref="Status"/> is <see cref="ReplayVerifyStatus.Match"/>.</summary>
        public bool IsMatch => Status == ReplayVerifyStatus.Match;

        /// <summary>First tick where expected and actual digests diverged (0 when Match or HostClassMismatch).</summary>
        public long FirstDivergentTick { get; }

        /// <summary>Expected digest at <see cref="FirstDivergentTick"/>.</summary>
        public ulong ExpectedDigest { get; }

        /// <summary>Actual digest at <see cref="FirstDivergentTick"/>.</summary>
        public ulong ActualDigest { get; }

        /// <summary>Expected host class when <see cref="Status"/> is <see cref="ReplayVerifyStatus.HostClassMismatch"/>.</summary>
        public string? ExpectedHostClass { get; }

        /// <summary>Actual host class when <see cref="Status"/> is <see cref="ReplayVerifyStatus.HostClassMismatch"/>.</summary>
        public string? ActualHostClass { get; }

        private ReplayVerifyResult(
            ReplayVerifyStatus status,
            long firstDivergentTick,
            ulong expectedDigest,
            ulong actualDigest,
            string? expectedHostClass,
            string? actualHostClass)
        {
            Status = status;
            FirstDivergentTick = firstDivergentTick;
            ExpectedDigest = expectedDigest;
            ActualDigest = actualDigest;
            ExpectedHostClass = expectedHostClass;
            ActualHostClass = actualHostClass;
        }

        /// <summary>Creates a matching verification result.</summary>
        public static ReplayVerifyResult Match()
            => new ReplayVerifyResult(ReplayVerifyStatus.Match, 0L, 0UL, 0UL, null, null);

        /// <summary>Creates a host-class mismatch refusal result.</summary>
        public static ReplayVerifyResult HostClassMismatch(string expectedHostClass, string actualHostClass)
            => new ReplayVerifyResult(ReplayVerifyStatus.HostClassMismatch, 0L, 0UL, 0UL, expectedHostClass, actualHostClass);

        /// <summary>Creates a digest divergence result.</summary>
        public static ReplayVerifyResult Diverged(long firstDivergentTick, ulong expectedDigest, ulong actualDigest)
            => new ReplayVerifyResult(ReplayVerifyStatus.Diverged, firstDivergentTick, expectedDigest, actualDigest, null, null);

        /// <inheritdoc />
        public bool Equals(ReplayVerifyResult other)
        {
            return Status == other.Status
                && FirstDivergentTick == other.FirstDivergentTick
                && ExpectedDigest == other.ExpectedDigest
                && ActualDigest == other.ActualDigest
                && string.Equals(ExpectedHostClass, other.ExpectedHostClass, StringComparison.Ordinal)
                && string.Equals(ActualHostClass, other.ActualHostClass, StringComparison.Ordinal);
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is ReplayVerifyResult other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode()
            => HashCode.Combine(Status, FirstDivergentTick, ExpectedDigest, ActualDigest, ExpectedHostClass, ActualHostClass);

        /// <summary>Equality operator.</summary>
        public static bool operator ==(ReplayVerifyResult left, ReplayVerifyResult right) => left.Equals(right);

        /// <summary>Inequality operator.</summary>
        public static bool operator !=(ReplayVerifyResult left, ReplayVerifyResult right) => !left.Equals(right);
    }

    /// <summary>
    /// Verifies deterministic replay determinism against a recorded <see cref="ValhallaReplayEnvelope"/>.
    /// </summary>
    public static class ValhallaReplayVerifier
    {
        /// <summary>
        /// Compares <paramref name="actual"/> against <paramref name="expected"/>, refusing mismatched
        /// <c>HostClass</c> and reporting the exact first divergent tick on digest mismatch.
        /// </summary>
        public static ReplayVerifyResult Verify(
            ValhallaReplayEnvelope expected,
            ValhallaReplayEnvelope actual)
        {
            if (expected == null) throw new ArgumentNullException(nameof(expected));
            if (actual == null) throw new ArgumentNullException(nameof(actual));

            if (!string.Equals(expected.HostClass, actual.HostClass, StringComparison.Ordinal))
            {
                return ReplayVerifyResult.HostClassMismatch(expected.HostClass, actual.HostClass);
            }

            int minFrames = Math.Min(expected.DigestFrames.Count, actual.DigestFrames.Count);
            for (int i = 0; i < minFrames; i++)
            {
                ReplayDigestFrame expFrame = expected.DigestFrames[i];
                ReplayDigestFrame actFrame = actual.DigestFrames[i];
                if (expFrame.Tick != actFrame.Tick || expFrame.Digest != actFrame.Digest)
                {
                    return ReplayVerifyResult.Diverged(expFrame.Tick, expFrame.Digest, actFrame.Digest);
                }
            }

            if (expected.DigestFrames.Count != actual.DigestFrames.Count)
            {
                if (expected.DigestFrames.Count > minFrames)
                {
                    ReplayDigestFrame extra = expected.DigestFrames[minFrames];
                    return ReplayVerifyResult.Diverged(extra.Tick, extra.Digest, 0UL);
                }
                else
                {
                    ReplayDigestFrame extra = actual.DigestFrames[minFrames];
                    return ReplayVerifyResult.Diverged(extra.Tick, 0UL, extra.Digest);
                }
            }

            if (expected.FinalDigest != actual.FinalDigest)
            {
                long tick = actual.DigestFrames.Count > 0
                    ? actual.DigestFrames[actual.DigestFrames.Count - 1].Tick
                    : 0L;
                return ReplayVerifyResult.Diverged(tick, expected.FinalDigest, actual.FinalDigest);
            }

            return ReplayVerifyResult.Match();
        }

        /// <summary>
        /// Re-runs <paramref name="fixture"/> on <paramref name="host"/> and verifies tick-by-tick digests
        /// against <paramref name="expected"/>, refusing mismatched <c>HostClass</c> before stepping.
        /// </summary>
        public static ReplayVerifyResult Verify<TBrain>(
            ValhallaReplayEnvelope expected,
            IVerseHost<TBrain> host,
            MatchFixture fixture,
            IReadOnlyList<TBrain> slotBrains)
        {
            if (expected == null) throw new ArgumentNullException(nameof(expected));
            if (host == null) throw new ArgumentNullException(nameof(host));
            if (fixture == null) throw new ArgumentNullException(nameof(fixture));
            if (slotBrains == null) throw new ArgumentNullException(nameof(slotBrains));

            VerseConfig config = host.Config ?? throw new InvalidOperationException("Host Config cannot be null.");
            if (!string.Equals(expected.HostClass, config.HostClass, StringComparison.Ordinal))
            {
                return ReplayVerifyResult.HostClassMismatch(expected.HostClass, config.HostClass);
            }

            MatchFixtureResult rerun = ValhallaMatchRunner.Run(
                host,
                fixture,
                slotBrains,
                captureReplay: true,
                submissionHashes: expected.SubmissionHashes);

            return Verify(expected, rerun.Replay!);
        }
    }
}
