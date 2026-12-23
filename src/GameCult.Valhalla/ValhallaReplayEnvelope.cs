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

        /// <summary>Simulation tick index when the command was recorded.</summary>
        public long Tick { get; }

        /// <summary>0-based contender slot identifier.</summary>
        public int SlotId { get; }

        /// <summary>Opaque serialized command payload bytes (defensive copy).</summary>
        public byte[] Payload => _payload == null || _payload.Length == 0
            ? Array.Empty<byte>()
            : (byte[])_payload.Clone();

        internal byte[] UnsafePayload => _payload ?? Array.Empty<byte>();

        /// <summary>
        /// Initializes a <see cref="ReplayCommandFrame"/>.
        /// </summary>
        public ReplayCommandFrame(long tick, int slotId, byte[] payload)
        {
            if (tick < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(tick), "Tick must be >= 0.");
            }
            if (slotId < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(slotId), "SlotId must be >= 0.");
            }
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
            byte[] a = UnsafePayload;
            byte[] b = other.UnsafePayload;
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
            byte[] p = UnsafePayload;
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
        /// <summary>Simulation tick index.</summary>
        public long Tick { get; }

        /// <summary>64-bit deterministic state digest at <see cref="Tick"/>.</summary>
        public ulong Digest { get; }

        /// <summary>
        /// Initializes a <see cref="ReplayDigestFrame"/>.
        /// </summary>
        public ReplayDigestFrame(long tick, ulong digest)
        {
            if (tick < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(tick), "Tick must be >= 0.");
            }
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
    /// Immutable deterministic replay envelope with bounded, validated versioned binary serialization.
    /// </summary>
    public sealed class ValhallaReplayEnvelope
    {
        /// <summary>Binary format magic bytes (<c>"VHLR"</c> little-endian).</summary>
        public const uint BinaryMagic = 0x524C4856u;

        /// <summary>Current binary envelope format version.</summary>
        public const int FormatVersion = 1;

        /// <summary>Maximum allowed submission hash entries in a single replay envelope.</summary>
        public const int MaxSubmissionHashes = 1024;

        /// <summary>Maximum allowed command frames in a single replay envelope.</summary>
        public const int MaxCommandFrames = 10_000_000;

        /// <summary>Maximum allowed digest frames in a single replay envelope.</summary>
        public const int MaxDigestFrames = 10_000_000;

        /// <summary>Maximum allowed UTF-8 byte length of any single string field.</summary>
        public const int MaxStringBytes = 1024 * 1024;

        /// <summary>Maximum allowed byte length of any single command payload.</summary>
        public const int MaxPayloadBytes = 16 * 1024 * 1024;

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
            if (string.IsNullOrWhiteSpace(verseId)) throw new ArgumentException("VerseId cannot be null or whitespace.", nameof(verseId));
            if (verseRev < 0) throw new ArgumentOutOfRangeException(nameof(verseRev), "VerseRev must be >= 0.");
            if (string.IsNullOrWhiteSpace(scenarioId)) throw new ArgumentException("ScenarioId cannot be null or whitespace.", nameof(scenarioId));
            if (string.IsNullOrWhiteSpace(hostClass)) throw new ArgumentException("HostClass cannot be null or whitespace.", nameof(hostClass));
            if (!double.IsFinite(fixedDt) || fixedDt <= 0.0) throw new ArgumentOutOfRangeException(nameof(fixedDt), "FixedDt must be finite and > 0.");

            VerseId = verseId;
            VerseRev = verseRev;
            CodeRev = codeRev ?? string.Empty;
            CatalogRev = catalogRev ?? string.Empty;
            ScenarioId = scenarioId;
            Seed = seed;
            HostClass = hostClass;
            FixedDt = fixedDt;

            if (submissionHashes == null) throw new ArgumentNullException(nameof(submissionHashes));
            if (commandFrames == null) throw new ArgumentNullException(nameof(commandFrames));
            if (digestFrames == null) throw new ArgumentNullException(nameof(digestFrames));
            if (submissionHashes.Count > MaxSubmissionHashes) throw new ArgumentOutOfRangeException(nameof(submissionHashes));
            if (commandFrames.Count > MaxCommandFrames) throw new ArgumentOutOfRangeException(nameof(commandFrames));
            if (digestFrames.Count > MaxDigestFrames) throw new ArgumentOutOfRangeException(nameof(digestFrames));

            var subCopy = new string[submissionHashes.Count];
            for (int i = 0; i < subCopy.Length; i++)
            {
                subCopy[i] = submissionHashes[i] ?? string.Empty;
            }
            SubmissionHashes = subCopy;

            var cmdCopy = new ReplayCommandFrame[commandFrames.Count];
            for (int i = 0; i < cmdCopy.Length; i++)
            {
                ReplayCommandFrame cf = commandFrames[i];
                if (cf.SlotId < 0) throw new ArgumentOutOfRangeException(nameof(commandFrames), "CommandFrame SlotId must be >= 0.");
                if (cf.Tick < 0) throw new ArgumentOutOfRangeException(nameof(commandFrames), "CommandFrame Tick must be >= 0.");
                cmdCopy[i] = new ReplayCommandFrame(cf.Tick, cf.SlotId, cf.UnsafePayload);
            }
            CommandFrames = cmdCopy;

            var digCopy = new ReplayDigestFrame[digestFrames.Count];
            for (int i = 0; i < digCopy.Length; i++)
            {
                ReplayDigestFrame df = digestFrames[i];
                if (df.Tick < 0) throw new ArgumentOutOfRangeException(nameof(digestFrames), "DigestFrame Tick must be >= 0.");
                digCopy[i] = df;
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
                byte[] payload = cf.UnsafePayload;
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
            ValhallaReplayEnvelope envelope = Read(reader);
            if (!stream.CanSeek && stream.ReadByte() != -1)
            {
                throw new InvalidDataException("Trailing bytes after ValhallaReplayEnvelope payload.");
            }
            return envelope;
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
        /// Reads a <see cref="ValhallaReplayEnvelope"/> from <paramref name="reader"/> with bounded pre-allocation checks.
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

            string verseId = ReadBoundedString(reader, MaxStringBytes);
            int verseRev = reader.ReadInt32();
            string codeRev = ReadBoundedString(reader, MaxStringBytes);
            string catalogRev = ReadBoundedString(reader, MaxStringBytes);
            string scenarioId = ReadBoundedString(reader, MaxStringBytes);
            int seed = reader.ReadInt32();
            string hostClass = ReadBoundedString(reader, MaxStringBytes);
            double fixedDt = reader.ReadDouble();

            if (string.IsNullOrWhiteSpace(verseId)) throw new InvalidDataException("Replay VerseId cannot be empty.");
            if (verseRev < 0) throw new InvalidDataException("Negative replay VerseRev.");
            if (string.IsNullOrWhiteSpace(scenarioId)) throw new InvalidDataException("Replay ScenarioId cannot be empty.");
            if (string.IsNullOrWhiteSpace(hostClass)) throw new InvalidDataException("Replay HostClass cannot be empty.");
            if (!double.IsFinite(fixedDt) || fixedDt <= 0.0) throw new InvalidDataException("Replay FixedDt must be finite and > 0.");

            int subCount = reader.ReadInt32();
            ValidateCollectionCount(reader, subCount, MaxSubmissionHashes, minBytesPerElement: 1L, "submission hash");
            var subs = new List<string>(Math.Min(subCount, 64));
            for (int i = 0; i < subCount; i++)
            {
                subs.Add(ReadBoundedString(reader, MaxStringBytes));
            }

            int cmdCount = reader.ReadInt32();
            ValidateCollectionCount(reader, cmdCount, MaxCommandFrames, minBytesPerElement: 16L, "command frame");
            var cmds = new List<ReplayCommandFrame>(Math.Min(cmdCount, 1024));
            for (int i = 0; i < cmdCount; i++)
            {
                long tick = reader.ReadInt64();
                int slotId = reader.ReadInt32();
                int payloadLen = reader.ReadInt32();
                if (tick < 0) throw new InvalidDataException("Negative command frame Tick.");
                if (slotId < 0) throw new InvalidDataException("Negative command frame SlotId.");
                if (payloadLen < 0 || payloadLen > MaxPayloadBytes)
                {
                    throw new InvalidDataException($"Invalid command payload length {payloadLen}.");
                }
                if (reader.BaseStream.CanSeek && payloadLen > RemainingBytes(reader))
                {
                    throw new EndOfStreamException("Command payload length exceeds remaining stream bytes.");
                }
                byte[] payload = payloadLen > 0 ? ReadExactBoundedBytes(reader, payloadLen) : Array.Empty<byte>();
                cmds.Add(new ReplayCommandFrame(tick, slotId, payload));
            }

            int digCount = reader.ReadInt32();
            ValidateCollectionCount(reader, digCount, MaxDigestFrames, minBytesPerElement: 16L, "digest frame");
            var digs = new List<ReplayDigestFrame>(Math.Min(digCount, 1024));
            for (int i = 0; i < digCount; i++)
            {
                long tick = reader.ReadInt64();
                ulong digest = reader.ReadUInt64();
                if (tick < 0) throw new InvalidDataException("Negative digest frame Tick.");
                digs.Add(new ReplayDigestFrame(tick, digest));
            }

            ulong finalDigest = reader.ReadUInt64();

            if (reader.BaseStream.CanSeek && reader.BaseStream.Position != reader.BaseStream.Length)
            {
                throw new InvalidDataException("Trailing bytes after ValhallaReplayEnvelope payload.");
            }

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

        private static long RemainingBytes(BinaryReader reader)
            => Math.Max(0L, reader.BaseStream.Length - reader.BaseStream.Position);

        private static void ValidateCollectionCount(
            BinaryReader reader,
            int count,
            int maxCount,
            long minBytesPerElement,
            string kind)
        {
            if (count < 0 || count > maxCount)
            {
                throw new InvalidDataException($"Invalid {kind} count {count}.");
            }
            if (reader.BaseStream.CanSeek)
            {
                long remaining = RemainingBytes(reader);
                if ((long)count > remaining / minBytesPerElement)
                {
                    throw new EndOfStreamException($"Corrupt {kind} count {count} exceeds remaining stream bytes ({remaining}).");
                }
            }
        }

        private static string ReadBoundedString(BinaryReader reader, int maxBytes)
        {
            int byteCount = Read7BitEncodedLength(reader);
            if (byteCount < 0 || byteCount > maxBytes)
            {
                throw new InvalidDataException($"Invalid string byte length {byteCount}.");
            }
            if (byteCount == 0)
            {
                return string.Empty;
            }
            if (reader.BaseStream.CanSeek && byteCount > RemainingBytes(reader))
            {
                throw new EndOfStreamException("String length exceeds remaining stream bytes.");
            }
            byte[] bytes = ReadExactBoundedBytes(reader, byteCount);
            return Encoding.UTF8.GetString(bytes);
        }

        private static int Read7BitEncodedLength(BinaryReader reader)
        {
            int count = 0;
            int shift = 0;
            for (int iter = 0; iter < 5; iter++)
            {
                byte b = reader.ReadByte();
                if (iter == 4 && (b & 0xF0) != 0)
                {
                    throw new InvalidDataException("Malformed 7-bit string length prefix.");
                }
                count |= (b & 0x7F) << shift;
                shift += 7;
                if ((b & 0x80) == 0)
                {
                    return count;
                }
            }
            throw new InvalidDataException("Malformed 7-bit string length prefix.");
        }

        private static byte[] ReadExactBoundedBytes(BinaryReader reader, int byteCount)
        {
            // Read in chunks so non-seekable truncated streams fail at EOF without multi-megabyte upfront allocation.
            if (reader.BaseStream.CanSeek || byteCount <= 65536)
            {
                byte[] buf = reader.ReadBytes(byteCount);
                if (buf.Length != byteCount)
                {
                    throw new EndOfStreamException("Unexpected end of stream reading replay bytes.");
                }
                return buf;
            }

            using var ms = new MemoryStream(65536);
            byte[] chunk = new byte[65536];
            int remaining = byteCount;
            while (remaining > 0)
            {
                int toRead = Math.Min(remaining, chunk.Length);
                int read = reader.Read(chunk, 0, toRead);
                if (read <= 0)
                {
                    throw new EndOfStreamException("Unexpected end of stream reading replay bytes.");
                }
                ms.Write(chunk, 0, read);
                remaining -= read;
            }
            return ms.ToArray();
        }
    }

    /// <summary>
    /// Outcome classification of <see cref="ValhallaReplayVerifier.Verify"/>.
    /// </summary>
    public enum ReplayVerifyStatus
    {
        /// <summary>All metadata, command frames, tick digests, and final digest matched.</summary>
        Match = 0,

        /// <summary>Refused verification because <c>HostClass</c> differed.</summary>
        HostClassMismatch = 1,

        /// <summary>Command frames, tick digests, or final digest diverged.</summary>
        Diverged = 2,

        /// <summary>Match inputs (VerseId, VerseRev, CodeRev, CatalogRev, ScenarioId, Seed, FixedDt, or SubmissionHashes) differed.</summary>
        MetadataMismatch = 3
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

        /// <summary>First tick where expected and actual streams diverged (0 when Match or HostClassMismatch).</summary>
        public long FirstDivergentTick { get; }

        /// <summary>Expected digest at <see cref="FirstDivergentTick"/>.</summary>
        public ulong ExpectedDigest { get; }

        /// <summary>Actual digest at <see cref="FirstDivergentTick"/>.</summary>
        public ulong ActualDigest { get; }

        /// <summary>Expected host class when <see cref="Status"/> is <see cref="ReplayVerifyStatus.HostClassMismatch"/>.</summary>
        public string? ExpectedHostClass { get; }

        /// <summary>Actual host class when <see cref="Status"/> is <see cref="ReplayVerifyStatus.HostClassMismatch"/>.</summary>
        public string? ActualHostClass { get; }

        /// <summary>Optional human-readable explanation of mismatch or divergence.</summary>
        public string? MismatchReason { get; }

        private ReplayVerifyResult(
            ReplayVerifyStatus status,
            long firstDivergentTick,
            ulong expectedDigest,
            ulong actualDigest,
            string? expectedHostClass,
            string? actualHostClass,
            string? mismatchReason)
        {
            Status = status;
            FirstDivergentTick = firstDivergentTick;
            ExpectedDigest = expectedDigest;
            ActualDigest = actualDigest;
            ExpectedHostClass = expectedHostClass;
            ActualHostClass = actualHostClass;
            MismatchReason = mismatchReason;
        }

        /// <summary>Creates a matching verification result.</summary>
        public static ReplayVerifyResult Match()
            => new ReplayVerifyResult(ReplayVerifyStatus.Match, 0L, 0UL, 0UL, null, null, null);

        /// <summary>Creates a host-class mismatch refusal result.</summary>
        public static ReplayVerifyResult HostClassMismatch(string expectedHostClass, string actualHostClass)
            => new ReplayVerifyResult(ReplayVerifyStatus.HostClassMismatch, 0L, 0UL, 0UL, expectedHostClass, actualHostClass, $"HostClass mismatch: expected '{expectedHostClass}', actual '{actualHostClass}'.");

        /// <summary>Creates a match-input metadata mismatch refusal result.</summary>
        public static ReplayVerifyResult MetadataMismatch(string reason)
            => new ReplayVerifyResult(ReplayVerifyStatus.MetadataMismatch, 0L, 0UL, 0UL, null, null, reason);

        /// <summary>Creates a digest or command stream divergence result.</summary>
        public static ReplayVerifyResult Diverged(long firstDivergentTick, ulong expectedDigest, ulong actualDigest, string? reason = null)
            => new ReplayVerifyResult(ReplayVerifyStatus.Diverged, firstDivergentTick, expectedDigest, actualDigest, null, null, reason);

        /// <inheritdoc />
        public bool Equals(ReplayVerifyResult other)
        {
            return Status == other.Status
                && FirstDivergentTick == other.FirstDivergentTick
                && ExpectedDigest == other.ExpectedDigest
                && ActualDigest == other.ActualDigest
                && string.Equals(ExpectedHostClass, other.ExpectedHostClass, StringComparison.Ordinal)
                && string.Equals(ActualHostClass, other.ActualHostClass, StringComparison.Ordinal)
                && string.Equals(MismatchReason, other.MismatchReason, StringComparison.Ordinal);
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is ReplayVerifyResult other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode()
            => HashCode.Combine(Status, FirstDivergentTick, ExpectedDigest, ActualDigest, ExpectedHostClass, ActualHostClass, MismatchReason);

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
        /// Compares <paramref name="actual"/> against <paramref name="expected"/> across host class,
        /// match metadata, submission hashes, command frames, tick digests, and final digest.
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

            if (!string.Equals(expected.VerseId, actual.VerseId, StringComparison.Ordinal))
            {
                return ReplayVerifyResult.MetadataMismatch($"VerseId mismatch: expected '{expected.VerseId}', actual '{actual.VerseId}'.");
            }
            if (expected.VerseRev != actual.VerseRev)
            {
                return ReplayVerifyResult.MetadataMismatch($"VerseRev mismatch: expected {expected.VerseRev}, actual {actual.VerseRev}.");
            }
            if (!string.Equals(expected.CodeRev, actual.CodeRev, StringComparison.Ordinal))
            {
                return ReplayVerifyResult.MetadataMismatch($"CodeRev mismatch: expected '{expected.CodeRev}', actual '{actual.CodeRev}'.");
            }
            if (!string.Equals(expected.CatalogRev, actual.CatalogRev, StringComparison.Ordinal))
            {
                return ReplayVerifyResult.MetadataMismatch($"CatalogRev mismatch: expected '{expected.CatalogRev}', actual '{actual.CatalogRev}'.");
            }
            if (!string.Equals(expected.ScenarioId, actual.ScenarioId, StringComparison.Ordinal))
            {
                return ReplayVerifyResult.MetadataMismatch($"ScenarioId mismatch: expected '{expected.ScenarioId}', actual '{actual.ScenarioId}'.");
            }
            if (expected.Seed != actual.Seed)
            {
                return ReplayVerifyResult.MetadataMismatch($"Seed mismatch: expected {expected.Seed}, actual {actual.Seed}.");
            }
            if (!expected.FixedDt.Equals(actual.FixedDt))
            {
                return ReplayVerifyResult.MetadataMismatch($"FixedDt mismatch: expected {expected.FixedDt}, actual {actual.FixedDt}.");
            }

            if (expected.SubmissionHashes.Count != actual.SubmissionHashes.Count)
            {
                return ReplayVerifyResult.MetadataMismatch($"SubmissionHashes count mismatch: expected {expected.SubmissionHashes.Count}, actual {actual.SubmissionHashes.Count}.");
            }
            for (int i = 0; i < expected.SubmissionHashes.Count; i++)
            {
                if (!string.Equals(expected.SubmissionHashes[i], actual.SubmissionHashes[i], StringComparison.Ordinal))
                {
                    return ReplayVerifyResult.MetadataMismatch($"SubmissionHashes[{i}] mismatch.");
                }
            }

            int minCmds = Math.Min(expected.CommandFrames.Count, actual.CommandFrames.Count);
            for (int i = 0; i < minCmds; i++)
            {
                ReplayCommandFrame expCmd = expected.CommandFrames[i];
                ReplayCommandFrame actCmd = actual.CommandFrames[i];
                if (!expCmd.Equals(actCmd))
                {
                    long tick = Math.Min(expCmd.Tick, actCmd.Tick);
                    return ReplayVerifyResult.Diverged(
                        tick,
                        FindDigestAtTick(expected.DigestFrames, tick),
                        FindDigestAtTick(actual.DigestFrames, tick),
                        $"CommandFrame[{i}] mismatch at tick {tick}.");
                }
            }
            if (expected.CommandFrames.Count != actual.CommandFrames.Count)
            {
                long tick = expected.CommandFrames.Count > minCmds
                    ? expected.CommandFrames[minCmds].Tick
                    : actual.CommandFrames[minCmds].Tick;
                return ReplayVerifyResult.Diverged(
                    tick,
                    FindDigestAtTick(expected.DigestFrames, tick),
                    FindDigestAtTick(actual.DigestFrames, tick),
                    $"CommandFrames count mismatch: expected {expected.CommandFrames.Count}, actual {actual.CommandFrames.Count}.");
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
        /// Validates <paramref name="host"/> and <paramref name="fixture"/> inputs against <paramref name="expected"/>,
        /// re-runs <paramref name="fixture"/> on <paramref name="host"/>, and verifies commands and tick digests.
        /// </summary>
        public static ReplayVerifyResult Verify<TBrain>(
            ValhallaReplayEnvelope expected,
            IVerseHost<TBrain> host,
            MatchFixture fixture,
            IReadOnlyList<TBrain> slotBrains,
            IReadOnlyList<string>? submissionHashes = null)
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
            if (!string.Equals(expected.VerseId, config.VerseId, StringComparison.Ordinal))
            {
                return ReplayVerifyResult.MetadataMismatch($"VerseId mismatch: expected '{expected.VerseId}', actual '{config.VerseId}'.");
            }
            if (expected.VerseRev != config.Revision)
            {
                return ReplayVerifyResult.MetadataMismatch($"VerseRev mismatch: expected {expected.VerseRev}, actual {config.Revision}.");
            }
            if (!string.Equals(expected.CodeRev, config.CodeRev, StringComparison.Ordinal))
            {
                return ReplayVerifyResult.MetadataMismatch($"CodeRev mismatch: expected '{expected.CodeRev}', actual '{config.CodeRev}'.");
            }
            if (!string.Equals(expected.CatalogRev, config.CatalogRev, StringComparison.Ordinal))
            {
                return ReplayVerifyResult.MetadataMismatch($"CatalogRev mismatch: expected '{expected.CatalogRev}', actual '{config.CatalogRev}'.");
            }
            if (!expected.FixedDt.Equals(config.FixedDt))
            {
                return ReplayVerifyResult.MetadataMismatch($"FixedDt mismatch: expected {expected.FixedDt}, actual {config.FixedDt}.");
            }
            if (!string.Equals(expected.ScenarioId, fixture.ScenarioId, StringComparison.Ordinal))
            {
                return ReplayVerifyResult.MetadataMismatch($"ScenarioId mismatch: expected '{expected.ScenarioId}', actual '{fixture.ScenarioId}'.");
            }
            if (expected.Seed != fixture.Seed)
            {
                return ReplayVerifyResult.MetadataMismatch($"Seed mismatch: expected {expected.Seed}, actual {fixture.Seed}.");
            }

            IReadOnlyList<string> effectiveHashes = submissionHashes ?? expected.SubmissionHashes;
            if (submissionHashes != null)
            {
                if (expected.SubmissionHashes.Count != submissionHashes.Count)
                {
                    return ReplayVerifyResult.MetadataMismatch($"SubmissionHashes count mismatch: expected {expected.SubmissionHashes.Count}, actual {submissionHashes.Count}.");
                }
                for (int i = 0; i < expected.SubmissionHashes.Count; i++)
                {
                    if (!string.Equals(expected.SubmissionHashes[i], submissionHashes[i], StringComparison.Ordinal))
                    {
                        return ReplayVerifyResult.MetadataMismatch($"SubmissionHashes[{i}] mismatch.");
                    }
                }
            }
            else if (expected.SubmissionHashes.Count > 0 && expected.SubmissionHashes.Count != config.SlotCount)
            {
                return ReplayVerifyResult.MetadataMismatch($"SubmissionHashes count ({expected.SubmissionHashes.Count}) does not match host SlotCount ({config.SlotCount}).");
            }

            MatchFixtureResult rerun = ValhallaMatchRunner.Run(
                host,
                fixture,
                slotBrains,
                captureReplay: true,
                submissionHashes: effectiveHashes);

            return Verify(expected, rerun.Replay!);
        }

        private static ulong FindDigestAtTick(IReadOnlyList<ReplayDigestFrame> frames, long tick)
        {
            for (int i = 0; i < frames.Count; i++)
            {
                if (frames[i].Tick == tick)
                {
                    return frames[i].Digest;
                }
            }
            return 0UL;
        }
    }
}
