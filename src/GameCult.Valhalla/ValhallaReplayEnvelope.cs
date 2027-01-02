using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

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

        /// <summary>0-based contender side identifier.</summary>
        public int SideId { get; }

        /// <summary>Opaque serialized command payload bytes (defensive copy).</summary>
        public byte[] Payload => _payload == null || _payload.Length == 0
            ? Array.Empty<byte>()
            : (byte[])_payload.Clone();

        internal byte[] UnsafePayload => _payload ?? Array.Empty<byte>();

        /// <summary>
        /// Initializes a <see cref="ReplayCommandFrame"/>.
        /// </summary>
        public ReplayCommandFrame(long tick, int sideId, byte[] payload)
        {
            if (tick < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(tick), "Tick must be >= 0.");
            }
            if (sideId < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(sideId), "SideId must be >= 0.");
            }
            if (payload != null && payload.Length > ValhallaReplayEnvelope.MaxPayloadBytes)
            {
                throw new ArgumentOutOfRangeException(nameof(payload), $"Payload length {payload.Length} exceeds MaxPayloadBytes.");
            }
            Tick = tick;
            SideId = sideId;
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
            if (Tick != other.Tick || SideId != other.SideId) return false;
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
            hc.Add(SideId);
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
    /// Recorded system event stored inside <see cref="ValhallaReplayEnvelope"/>.
    /// </summary>
    public readonly struct ReplaySystemEvent : IEquatable<ReplaySystemEvent>
    {
        private readonly byte[]? _payload;

        /// <summary>Simulation tick index when the event occurred.</summary>
        public long Tick { get; }

        /// <summary>Classification of the system event.</summary>
        public RecordedSystemEventKind EventKind { get; }

        /// <summary>Opaque event payload bytes (defensive copy).</summary>
        public byte[] Payload => _payload == null || _payload.Length == 0
            ? Array.Empty<byte>()
            : (byte[])_payload.Clone();

        internal byte[] UnsafePayload => _payload ?? Array.Empty<byte>();

        /// <summary>
        /// Initializes a <see cref="ReplaySystemEvent"/>.
        /// </summary>
        public ReplaySystemEvent(long tick, RecordedSystemEventKind eventKind, byte[] payload)
        {
            if (tick < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(tick), "Tick must be >= 0.");
            }
            if (!Enum.IsDefined(typeof(RecordedSystemEventKind), eventKind))
            {
                throw new ArgumentOutOfRangeException(nameof(eventKind), "Invalid RecordedSystemEventKind.");
            }
            if (payload != null && payload.Length > ValhallaReplayEnvelope.MaxPayloadBytes)
            {
                throw new ArgumentOutOfRangeException(nameof(payload), $"Payload length {payload.Length} exceeds MaxPayloadBytes.");
            }
            Tick = tick;
            EventKind = eventKind;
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
        public bool Equals(ReplaySystemEvent other)
        {
            if (Tick != other.Tick || EventKind != other.EventKind) return false;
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
        public override bool Equals(object? obj) => obj is ReplaySystemEvent other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(Tick);
            hc.Add(EventKind);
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
    /// Immutable deterministic replay envelope (VHLR v3 (v2 read-compatible)) with bounded, validated versioned binary serialization.
    /// </summary>
    public sealed class ValhallaReplayEnvelope
    {
        /// <summary>Binary format magic bytes (<c>"VHLR"</c> little-endian).</summary>
        public const uint BinaryMagic = 0x524C4856u;

        /// <summary>Current binary envelope format version (v3; v2 also accepted on read).</summary>
        public const int FormatVersion = 3;

        /// <summary>Maximum allowed submission hash entries in a single replay envelope.</summary>
        public const int MaxSubmissionHashes = 1024;

        /// <summary>Maximum allowed command frames in a single replay envelope.</summary>
        public const int MaxCommandFrames = 10_000_000;

        /// <summary>Maximum allowed digest frames in a single replay envelope.</summary>
        public const int MaxDigestFrames = 10_000_000;

        /// <summary>Maximum allowed system events in a single replay envelope.</summary>
        public const int MaxSystemEvents = 10_000_000;

        /// <summary>Maximum allowed UTF-8 byte length of any single string field.</summary>
        public const int MaxStringBytes = 1024 * 1024;

        /// <summary>Maximum allowed byte length of any single command or event payload.</summary>
        public const int MaxPayloadBytes = 16 * 1024 * 1024;

        /// <summary>Maximum cumulative decoded bytes permitted when reading an envelope from a non-seekable stream.</summary>
        public const long MaxNonSeekableEnvelopeBytes = 64L * 1024 * 1024;

        /// <summary>Maximum total byte size permitted when reading a replay envelope from seekable or non-seekable streams.</summary>
        public const long MaxEnvelopeBytes = MaxNonSeekableEnvelopeBytes;

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        /// <summary>Verse identifier.</summary>
        public string VerseId { get; }

        /// <summary>Verse rules revision.</summary>
        public int VerseRev { get; }

        /// <summary>League identifier.</summary>
        public string LeagueId { get; }

        /// <summary>Simulation engine code revision.</summary>
        public string CodeRev { get; }

        /// <summary>Scenario/catalog revision.</summary>
        public string CatalogRev { get; }

        /// <summary>Ontology schema digest.</summary>
        public string OntologyDigest { get; }

        /// <summary>Scenario identifier.</summary>
        public string ScenarioId { get; }

        /// <summary>Deterministic simulation seed.</summary>
        public int Seed { get; }

        /// <summary>Optional scenario variant tag.</summary>
        public string VariantTag { get; }

        /// <summary>Roster topology for this match.</summary>
        public VerseRosterSpec Roster { get; }

        /// <summary>Bot identifier assigned to each side (<c>Count == Roster.SideCount</c>).</summary>
        public IReadOnlyList<string> SideBotIds { get; }

        /// <summary>Reason the match terminated.</summary>
        public MatchEndReason EndReason { get; }

        /// <summary>Configured maximum simulated duration in seconds.</summary>
        public double MaxSimSeconds { get; }

        /// <summary>Final simulated time in seconds.</summary>
        public double SimTime { get; }

        /// <summary>Total ticks executed in this match.</summary>
        public long TickCount { get; }

        /// <summary>Fixed simulation step duration in seconds.</summary>
        public double FixedDt { get; }

        /// <summary>Configured per-decision CPU budget in milliseconds.</summary>
        public double CpuBudgetMs { get; }

        /// <summary>Configured CPU budget enforcement policy.</summary>
        public CpuBudgetPolicy CpuPolicy { get; }

        /// <summary>Canonical host determinism class.</summary>
        public HostDeterminismClass HostClass { get; }

        /// <summary>64-hex lowercase submission content hashes per side (empty or <c>Count == Roster.SideCount</c>).</summary>
        public IReadOnlyList<string> SubmissionHashes { get; }

        /// <summary>Recorded per-tick command frames.</summary>
        public IReadOnlyList<ReplayCommandFrame> CommandFrames { get; }

        /// <summary>Recorded per-tick state digest frames.</summary>
        public IReadOnlyList<ReplayDigestFrame> DigestFrames { get; }

        /// <summary>Recorded system events.</summary>
        public IReadOnlyList<ReplaySystemEvent> SystemEvents { get; }

        /// <summary>Final 64-bit state digest at match end.</summary>
        public ulong FinalDigest { get; }

        /// <summary>Number of initial decision calls per side excluded from CPU budget enforcement.</summary>
        public int CpuWarmupCalls { get; }

        /// <summary>Consecutive over-budget decision calls required to trigger CPU budget enforcement.</summary>
        public int CpuConsecutiveViolationsToForfeit { get; }

        /// <summary>
        /// Initializes an immutable <see cref="ValhallaReplayEnvelope"/> (VHLR v3).
        /// </summary>
        public ValhallaReplayEnvelope(
            string verseId,
            int verseRev,
            string leagueId,
            string codeRev,
            string catalogRev,
            string ontologyDigest,
            string scenarioId,
            int seed,
            string variantTag,
            VerseRosterSpec roster,
            IReadOnlyList<string> sideBotIds,
            MatchEndReason endReason,
            double maxSimSeconds,
            double simTime,
            long tickCount,
            double fixedDt,
            double cpuBudgetMs,
            CpuBudgetPolicy cpuPolicy,
            HostDeterminismClass hostClass,
            IReadOnlyList<string> submissionHashes,
            IReadOnlyList<ReplayCommandFrame> commandFrames,
            IReadOnlyList<ReplayDigestFrame> digestFrames,
            IReadOnlyList<ReplaySystemEvent> systemEvents,
            ulong finalDigest,
            int cpuWarmupCalls = 0,
            int cpuConsecutiveViolationsToForfeit = 1)
        {
            if (string.IsNullOrWhiteSpace(verseId)) throw new ArgumentException("VerseId cannot be null or whitespace.", nameof(verseId));
            if (verseRev < 0) throw new ArgumentOutOfRangeException(nameof(verseRev), "VerseRev must be >= 0.");
            if (string.IsNullOrWhiteSpace(leagueId)) throw new ArgumentException("LeagueId cannot be null or whitespace.", nameof(leagueId));
            if (!string.IsNullOrEmpty(ontologyDigest) && !IsValidSha256Hex(ontologyDigest))
            {
                throw new ArgumentException("OntologyDigest must be null/empty or a 64-character lowercase SHA-256 hex digest.", nameof(ontologyDigest));
            }
            if (string.IsNullOrWhiteSpace(scenarioId)) throw new ArgumentException("ScenarioId cannot be null or whitespace.", nameof(scenarioId));
            if (roster == null) throw new ArgumentNullException(nameof(roster));
            if (sideBotIds == null) throw new ArgumentNullException(nameof(sideBotIds));
            if (sideBotIds.Count != roster.SideCount)
            {
                throw new ArgumentException($"SideBotIds length ({sideBotIds.Count}) must match Roster.SideCount ({roster.SideCount}).", nameof(sideBotIds));
            }
            if (!Enum.IsDefined(typeof(MatchEndReason), endReason)) throw new ArgumentOutOfRangeException(nameof(endReason));
            if (!double.IsFinite(maxSimSeconds) || maxSimSeconds <= 0.0) throw new ArgumentOutOfRangeException(nameof(maxSimSeconds));
            if (!double.IsFinite(simTime) || simTime < 0.0) throw new ArgumentOutOfRangeException(nameof(simTime));
            if (tickCount < 0) throw new ArgumentOutOfRangeException(nameof(tickCount));
            if (!double.IsFinite(fixedDt) || fixedDt <= 0.0) throw new ArgumentOutOfRangeException(nameof(fixedDt));
            if (!double.IsFinite(cpuBudgetMs) || cpuBudgetMs < 0.0) throw new ArgumentOutOfRangeException(nameof(cpuBudgetMs));
            if (!Enum.IsDefined(typeof(CpuBudgetPolicy), cpuPolicy)) throw new ArgumentOutOfRangeException(nameof(cpuPolicy));
            if (cpuWarmupCalls < 0) throw new ArgumentOutOfRangeException(nameof(cpuWarmupCalls));
            if (cpuConsecutiveViolationsToForfeit < 1) throw new ArgumentOutOfRangeException(nameof(cpuConsecutiveViolationsToForfeit));
            if (hostClass == null) throw new ArgumentNullException(nameof(hostClass));
            if (submissionHashes == null) throw new ArgumentNullException(nameof(submissionHashes));
            if (commandFrames == null) throw new ArgumentNullException(nameof(commandFrames));
            if (digestFrames == null) throw new ArgumentNullException(nameof(digestFrames));
            if (systemEvents == null) throw new ArgumentNullException(nameof(systemEvents));
            if (submissionHashes.Count > MaxSubmissionHashes) throw new ArgumentOutOfRangeException(nameof(submissionHashes));
            if (submissionHashes.Count > 0 && submissionHashes.Count != roster.SideCount)
            {
                throw new ArgumentException($"Non-empty SubmissionHashes length ({submissionHashes.Count}) must match Roster.SideCount ({roster.SideCount}).", nameof(submissionHashes));
            }
            if (commandFrames.Count > MaxCommandFrames) throw new ArgumentOutOfRangeException(nameof(commandFrames));
            if (digestFrames.Count > MaxDigestFrames) throw new ArgumentOutOfRangeException(nameof(digestFrames));
            if (systemEvents.Count > MaxSystemEvents) throw new ArgumentOutOfRangeException(nameof(systemEvents));

            var sideBotsCopy = new string[sideBotIds.Count];
            for (int i = 0; i < sideBotsCopy.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(sideBotIds[i]))
                {
                    throw new ArgumentException($"SideBotIds[{i}] cannot be null or whitespace.", nameof(sideBotIds));
                }
                sideBotsCopy[i] = sideBotIds[i];
            }

            var subCopy = new string[submissionHashes.Count];
            for (int i = 0; i < subCopy.Length; i++)
            {
                string hash = submissionHashes[i] ?? string.Empty;
                if (!IsValidSha256Hex(hash))
                {
                    throw new ArgumentException($"SubmissionHashes[{i}] must be a 64-character lowercase SHA-256 hex digest.", nameof(submissionHashes));
                }
                subCopy[i] = hash;
            }

            var cmdCopy = new ReplayCommandFrame[commandFrames.Count];
            long prevCmdTick = 0;
            for (int i = 0; i < cmdCopy.Length; i++)
            {
                ReplayCommandFrame cf = commandFrames[i];
                if (cf.SideId < 0 || cf.SideId >= roster.SideCount)
                {
                    throw new ArgumentOutOfRangeException(nameof(commandFrames), $"CommandFrame[{i}] SideId {cf.SideId} out of [0, {roster.SideCount}).");
                }
                if (cf.Tick < 0 || cf.Tick > tickCount || cf.Tick < prevCmdTick)
                {
                    throw new ArgumentOutOfRangeException(nameof(commandFrames), $"CommandFrame[{i}] Tick {cf.Tick} invalid or out of order.");
                }
                prevCmdTick = cf.Tick;
                cmdCopy[i] = new ReplayCommandFrame(cf.Tick, cf.SideId, cf.UnsafePayload);
            }

            var digCopy = new ReplayDigestFrame[digestFrames.Count];
            long prevDigTick = 0;
            for (int i = 0; i < digCopy.Length; i++)
            {
                ReplayDigestFrame df = digestFrames[i];
                if (df.Tick < 0 || df.Tick > tickCount || df.Tick < prevDigTick)
                {
                    throw new ArgumentOutOfRangeException(nameof(digestFrames), $"DigestFrame[{i}] Tick {df.Tick} invalid or out of order.");
                }
                prevDigTick = df.Tick;
                digCopy[i] = df;
            }

            var evtCopy = new ReplaySystemEvent[systemEvents.Count];
            long prevEvtTick = 0;
            for (int i = 0; i < evtCopy.Length; i++)
            {
                ReplaySystemEvent ev = systemEvents[i];
                if (ev.Tick < 0 || ev.Tick > tickCount || ev.Tick < prevEvtTick)
                {
                    throw new ArgumentOutOfRangeException(nameof(systemEvents), $"SystemEvent[{i}] Tick {ev.Tick} invalid or out of order.");
                }
                if (!Enum.IsDefined(typeof(RecordedSystemEventKind), ev.EventKind))
                {
                    throw new ArgumentOutOfRangeException(nameof(systemEvents), $"SystemEvent[{i}] invalid EventKind.");
                }
                prevEvtTick = ev.Tick;
                evtCopy[i] = new ReplaySystemEvent(ev.Tick, ev.EventKind, ev.UnsafePayload);
            }

            VerseId = verseId;
            VerseRev = verseRev;
            LeagueId = leagueId;
            CodeRev = codeRev ?? string.Empty;
            CatalogRev = catalogRev ?? string.Empty;
            OntologyDigest = ontologyDigest ?? string.Empty;
            ScenarioId = scenarioId;
            Seed = seed;
            VariantTag = variantTag ?? string.Empty;
            Roster = roster;
            SideBotIds = sideBotsCopy;
            EndReason = endReason;
            MaxSimSeconds = maxSimSeconds;
            SimTime = simTime;
            TickCount = tickCount;
            FixedDt = fixedDt;
            CpuBudgetMs = cpuBudgetMs;
            CpuPolicy = cpuPolicy;
            HostClass = hostClass;
            SubmissionHashes = subCopy;
            CommandFrames = cmdCopy;
            DigestFrames = digCopy;
            SystemEvents = evtCopy;
            FinalDigest = finalDigest;
            CpuWarmupCalls = cpuWarmupCalls;
            CpuConsecutiveViolationsToForfeit = cpuConsecutiveViolationsToForfeit;
        }

        /// <summary>Returns true if <paramref name="value"/> is a 64-character lowercase SHA-256 hex digest.</summary>
        public static bool IsValidSha256Hex(string? value)
        {
            if (value == null || value.Length != 64)
            {
                return false;
            }
            for (int i = 0; i < 64; i++)
            {
                char c = value[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Serializes this replay envelope in deterministic VHLR v3 (v2 read-compatible) binary format to <paramref name="stream"/>.
        /// </summary>
        public void Write(Stream stream)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
            Write(writer);
        }

        /// <summary>
        /// Serializes this replay envelope in deterministic VHLR v3 (v2 read-compatible) binary format to <paramref name="writer"/>.
        /// </summary>
        public void Write(BinaryWriter writer)
        {
            if (writer == null) throw new ArgumentNullException(nameof(writer));

            long serializedBytes = ComputeSerializedByteCount();
            if (serializedBytes > MaxEnvelopeBytes)
            {
                throw new InvalidOperationException(
                    $"ValhallaReplayEnvelope serialized byte length ({serializedBytes}) exceeds MaxEnvelopeBytes ({MaxEnvelopeBytes} bytes).");
            }

            writer.Write(BinaryMagic);
            writer.Write(FormatVersion);
            writer.Write(VerseId);
            writer.Write(VerseRev);
            writer.Write(LeagueId);
            writer.Write(CodeRev);
            writer.Write(CatalogRev);
            writer.Write(OntologyDigest);
            writer.Write(ScenarioId);
            writer.Write(Seed);
            writer.Write(VariantTag);
            writer.Write(HostClass.ToString());
            writer.Write((int)EndReason);
            writer.Write(MaxSimSeconds);
            writer.Write(SimTime);
            writer.Write(TickCount);
            writer.Write(FixedDt);
            writer.Write(CpuBudgetMs);
            writer.Write((int)CpuPolicy);

            writer.Write(Roster.SideCount);
            for (int i = 0; i < Roster.SideCount; i++)
            {
                SideSpec side = Roster.Sides[i];
                writer.Write(side.RoleId);
                writer.Write(side.UnitCount);
            }

            for (int i = 0; i < SideBotIds.Count; i++)
            {
                writer.Write(SideBotIds[i]);
            }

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
                writer.Write(cf.SideId);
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

            writer.Write(SystemEvents.Count);
            for (int i = 0; i < SystemEvents.Count; i++)
            {
                ReplaySystemEvent ev = SystemEvents[i];
                writer.Write(ev.Tick);
                writer.Write((int)ev.EventKind);
                byte[] payload = ev.UnsafePayload;
                writer.Write(payload.Length);
                if (payload.Length > 0)
                {
                    writer.Write(payload);
                }
            }

            writer.Write(FinalDigest);
            writer.Write(CpuWarmupCalls);
            writer.Write(CpuConsecutiveViolationsToForfeit);
        }

        /// <summary>
        /// Serializes this replay envelope to a byte array.
        /// </summary>
        public byte[] ToBytes()
        {
            using var ms = new MemoryStream();
            Write(ms);
            if (ms.Length > MaxEnvelopeBytes)
            {
                throw new InvalidOperationException(
                    $"ValhallaReplayEnvelope serialized byte length ({ms.Length}) exceeds MaxEnvelopeBytes ({MaxEnvelopeBytes} bytes).");
            }
            return ms.ToArray();
        }

        private static int EncodedStringByteCount(string value)
        {
            int utf8Bytes = Encoding.UTF8.GetByteCount(value);
            int prefixBytes = 1;
            int remaining = utf8Bytes;
            while (remaining >= 0x80)
            {
                remaining >>= 7;
                prefixBytes++;
            }
            return prefixBytes + utf8Bytes;
        }

        private long ComputeSerializedByteCount()
        {
            long total = 4L + 4L
                + EncodedStringByteCount(VerseId)
                + 4L
                + EncodedStringByteCount(LeagueId)
                + EncodedStringByteCount(CodeRev)
                + EncodedStringByteCount(CatalogRev)
                + EncodedStringByteCount(OntologyDigest)
                + EncodedStringByteCount(ScenarioId)
                + 4L
                + EncodedStringByteCount(VariantTag)
                + EncodedStringByteCount(HostClass.ToString())
                + 4L
                + 8L
                + 8L
                + 8L
                + 8L
                + 8L
                + 4L
                + 4L;

            for (int i = 0; i < Roster.SideCount; i++)
            {
                total = checked(total + EncodedStringByteCount(Roster.Sides[i].RoleId) + 4L);
            }
            for (int i = 0; i < SideBotIds.Count; i++)
            {
                total = checked(total + EncodedStringByteCount(SideBotIds[i]));
            }
            total = checked(total + 4L);
            for (int i = 0; i < SubmissionHashes.Count; i++)
            {
                total = checked(total + EncodedStringByteCount(SubmissionHashes[i]));
            }
            total = checked(total + 4L);
            for (int i = 0; i < CommandFrames.Count; i++)
            {
                total = checked(total + 8L + 4L + 4L + CommandFrames[i].UnsafePayload.Length);
            }
            total = checked(total + 4L + (long)DigestFrames.Count * 16L);
            total = checked(total + 4L);
            for (int i = 0; i < SystemEvents.Count; i++)
            {
                total = checked(total + 8L + 4L + 4L + SystemEvents[i].UnsafePayload.Length);
            }
            return checked(total + 8L + 4L + 4L);
        }

        /// <summary>
        /// Reads a <see cref="ValhallaReplayEnvelope"/> from <paramref name="stream"/>.
        /// </summary>
        public static ValhallaReplayEnvelope Read(Stream stream)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            using var reader = new BinaryReader(stream, StrictUtf8, leaveOpen: true);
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
            if (reader.BaseStream.CanSeek && RemainingBytes(reader) > MaxEnvelopeBytes)
            {
                throw new InvalidDataException(
                    $"ValhallaReplayEnvelope byte length ({RemainingBytes(reader)}) exceeds MaxEnvelopeBytes ({MaxEnvelopeBytes} bytes).");
            }

            uint magic = reader.ReadUInt32();
            if (magic != BinaryMagic)
            {
                throw new InvalidDataException($"Invalid ValhallaReplayEnvelope magic 0x{magic:X8}.");
            }

            int version = reader.ReadInt32();
            if (version != 2 && version != FormatVersion)
            {
                throw new InvalidDataException($"Unsupported ValhallaReplayEnvelope version {version} (expected {FormatVersion} or 2).");
            }

            long nonSeekableDecodedBytes = 0L;
            string verseId = ReadBoundedString(reader, MaxStringBytes, ref nonSeekableDecodedBytes);
            int verseRev = reader.ReadInt32();
            string leagueId = ReadBoundedString(reader, MaxStringBytes, ref nonSeekableDecodedBytes);
            string codeRev = ReadBoundedString(reader, MaxStringBytes, ref nonSeekableDecodedBytes);
            string catalogRev = ReadBoundedString(reader, MaxStringBytes, ref nonSeekableDecodedBytes);
            string ontologyDigest = ReadBoundedString(reader, MaxStringBytes, ref nonSeekableDecodedBytes);
            string scenarioId = ReadBoundedString(reader, MaxStringBytes, ref nonSeekableDecodedBytes);
            int seed = reader.ReadInt32();
            string variantTag = ReadBoundedString(reader, MaxStringBytes, ref nonSeekableDecodedBytes);
            string hostClassRaw = ReadBoundedString(reader, MaxStringBytes, ref nonSeekableDecodedBytes);
            int endReasonRaw = reader.ReadInt32();
            double maxSimSeconds = reader.ReadDouble();
            double simTime = reader.ReadDouble();
            long tickCount = reader.ReadInt64();
            double fixedDt = reader.ReadDouble();
            double cpuBudgetMs = reader.ReadDouble();
            int cpuPolicyRaw = reader.ReadInt32();

            if (string.IsNullOrWhiteSpace(verseId)) throw new InvalidDataException("Replay VerseId cannot be empty.");
            if (verseRev < 0) throw new InvalidDataException("Negative replay VerseRev.");
            if (string.IsNullOrWhiteSpace(leagueId)) throw new InvalidDataException("Replay LeagueId cannot be empty.");
            if (!string.IsNullOrEmpty(ontologyDigest) && !IsValidSha256Hex(ontologyDigest))
            {
                throw new InvalidDataException($"Replay OntologyDigest '{ontologyDigest}' is not a valid 64-character lowercase SHA-256 hex digest.");
            }
            if (string.IsNullOrWhiteSpace(scenarioId)) throw new InvalidDataException("Replay ScenarioId cannot be empty.");
            if (!HostDeterminismClass.TryParse(hostClassRaw, out HostDeterminismClass? hostClass) ||
                hostClass is null ||
                !string.Equals(hostClassRaw, hostClass.ToString(), StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Invalid or non-canonical replay HostClass '{hostClassRaw}'.");
            }
            if (!Enum.IsDefined(typeof(MatchEndReason), endReasonRaw))
            {
                throw new InvalidDataException($"Invalid replay EndReason {endReasonRaw}.");
            }
            if (!double.IsFinite(maxSimSeconds) || maxSimSeconds <= 0.0) throw new InvalidDataException("Replay MaxSimSeconds must be finite and > 0.");
            if (!double.IsFinite(simTime) || simTime < 0.0) throw new InvalidDataException("Replay SimTime must be finite and >= 0.");
            if (tickCount < 0) throw new InvalidDataException("Negative replay TickCount.");
            if (!double.IsFinite(fixedDt) || fixedDt <= 0.0) throw new InvalidDataException("Replay FixedDt must be finite and > 0.");
            if (!double.IsFinite(cpuBudgetMs) || cpuBudgetMs < 0.0) throw new InvalidDataException("Replay CpuBudgetMs must be finite and >= 0.");
            if (!Enum.IsDefined(typeof(CpuBudgetPolicy), cpuPolicyRaw))
            {
                throw new InvalidDataException($"Invalid replay CpuPolicy {cpuPolicyRaw}.");
            }

            int sideCount = reader.ReadInt32();
            if (sideCount < 1 || sideCount > VerseRosterSpec.MaxSides)
            {
                throw new InvalidDataException($"Invalid replay SideCount {sideCount}.");
            }
            ValidateCollectionCount(reader, sideCount, VerseRosterSpec.MaxSides, minBytesPerElement: 5L, "roster side");
            var sides = new SideSpec[sideCount];
            long totalUnits = 0L;
            for (int i = 0; i < sideCount; i++)
            {
                string roleId = ReadBoundedString(reader, MaxStringBytes, ref nonSeekableDecodedBytes);
                int unitCount = reader.ReadInt32();
                if (string.IsNullOrWhiteSpace(roleId))
                {
                    throw new InvalidDataException($"Replay Sides[{i}] RoleId cannot be empty.");
                }
                if (unitCount < 1)
                {
                    throw new InvalidDataException($"Replay Sides[{i}] UnitCount must be >= 1.");
                }
                totalUnits += unitCount;
                if (totalUnits > int.MaxValue)
                {
                    throw new InvalidDataException($"Replay total unit count exceeds {int.MaxValue}.");
                }
                sides[i] = new SideSpec(roleId, unitCount);
            }
            var roster = new VerseRosterSpec(sides);

            ValidateCollectionCount(reader, sideCount, VerseRosterSpec.MaxSides, minBytesPerElement: 1L, "side bot id");
            var sideBotIds = new string[sideCount];
            for (int i = 0; i < sideCount; i++)
            {
                string botId = ReadBoundedString(reader, MaxStringBytes, ref nonSeekableDecodedBytes);
                if (string.IsNullOrWhiteSpace(botId))
                {
                    throw new InvalidDataException($"Replay SideBotIds[{i}] cannot be empty.");
                }
                sideBotIds[i] = botId;
            }

            int subCount = reader.ReadInt32();
            ValidateCollectionCount(reader, subCount, MaxSubmissionHashes, minBytesPerElement: 1L, "submission hash");
            if (subCount != 0 && subCount != sideCount)
            {
                throw new InvalidDataException($"Replay SubmissionHashes count {subCount} must be 0 or {sideCount}.");
            }
            var subs = new List<string>(Math.Min(subCount, 64));
            for (int i = 0; i < subCount; i++)
            {
                string hash = ReadBoundedString(reader, MaxStringBytes, ref nonSeekableDecodedBytes);
                if (!IsValidSha256Hex(hash))
                {
                    throw new InvalidDataException($"Replay SubmissionHashes[{i}] is not a 64-hex lowercase SHA-256.");
                }
                subs.Add(hash);
            }

            int cmdCount = reader.ReadInt32();
            ValidateCollectionCount(reader, cmdCount, MaxCommandFrames, minBytesPerElement: 16L, "command frame");
            var cmds = new List<ReplayCommandFrame>(Math.Min(cmdCount, 1024));
            long prevCmdTick = 0;
            for (int i = 0; i < cmdCount; i++)
            {
                long tick = reader.ReadInt64();
                int sideId = reader.ReadInt32();
                int payloadLen = reader.ReadInt32();
                if (tick < 0 || tick > tickCount || tick < prevCmdTick)
                {
                    throw new InvalidDataException($"Invalid or out-of-order command frame Tick {tick}.");
                }
                prevCmdTick = tick;
                if (sideId < 0 || sideId >= sideCount)
                {
                    throw new InvalidDataException($"Command frame SideId {sideId} out of [0, {sideCount}).");
                }
                if (payloadLen < 0 || payloadLen > MaxPayloadBytes)
                {
                    throw new InvalidDataException($"Invalid command payload length {payloadLen}.");
                }
                AccountNonSeekableBytes(reader, ref nonSeekableDecodedBytes, 16L + payloadLen);
                if (reader.BaseStream.CanSeek && payloadLen > RemainingBytes(reader))
                {
                    throw new EndOfStreamException("Command payload length exceeds remaining stream bytes.");
                }
                byte[] payload = payloadLen > 0 ? ReadExactBoundedBytes(reader, payloadLen) : Array.Empty<byte>();
                cmds.Add(new ReplayCommandFrame(tick, sideId, payload));
            }

            int digCount = reader.ReadInt32();
            ValidateCollectionCount(reader, digCount, MaxDigestFrames, minBytesPerElement: 16L, "digest frame");
            var digs = new List<ReplayDigestFrame>(Math.Min(digCount, 1024));
            long prevDigTick = 0;
            for (int i = 0; i < digCount; i++)
            {
                AccountNonSeekableBytes(reader, ref nonSeekableDecodedBytes, 16L);
                long tick = reader.ReadInt64();
                ulong digest = reader.ReadUInt64();
                if (tick < 0 || tick > tickCount || tick < prevDigTick)
                {
                    throw new InvalidDataException($"Invalid or out-of-order digest frame Tick {tick}.");
                }
                prevDigTick = tick;
                digs.Add(new ReplayDigestFrame(tick, digest));
            }

            int evtCount = reader.ReadInt32();
            ValidateCollectionCount(reader, evtCount, MaxSystemEvents, minBytesPerElement: 16L, "system event");
            var evts = new List<ReplaySystemEvent>(Math.Min(evtCount, 1024));
            long prevEvtTick = 0;
            for (int i = 0; i < evtCount; i++)
            {
                long tick = reader.ReadInt64();
                int kindRaw = reader.ReadInt32();
                int payloadLen = reader.ReadInt32();
                if (tick < 0 || tick > tickCount || tick < prevEvtTick)
                {
                    throw new InvalidDataException($"Invalid or out-of-order system event Tick {tick}.");
                }
                prevEvtTick = tick;
                if (!Enum.IsDefined(typeof(RecordedSystemEventKind), kindRaw))
                {
                    throw new InvalidDataException($"Invalid system event kind {kindRaw}.");
                }
                if (payloadLen < 0 || payloadLen > MaxPayloadBytes)
                {
                    throw new InvalidDataException($"Invalid system event payload length {payloadLen}.");
                }
                AccountNonSeekableBytes(reader, ref nonSeekableDecodedBytes, 16L + payloadLen);
                if (reader.BaseStream.CanSeek && payloadLen > RemainingBytes(reader))
                {
                    throw new EndOfStreamException("System event payload length exceeds remaining stream bytes.");
                }
                byte[] payload = payloadLen > 0 ? ReadExactBoundedBytes(reader, payloadLen) : Array.Empty<byte>();
                evts.Add(new ReplaySystemEvent(tick, (RecordedSystemEventKind)kindRaw, payload));
            }

            ulong finalDigest = reader.ReadUInt64();
            int cpuWarmupCalls = 0;
            int cpuConsecutiveViolationsToForfeit = 1;
            if (version >= 3)
            {
                cpuWarmupCalls = reader.ReadInt32();
                cpuConsecutiveViolationsToForfeit = reader.ReadInt32();
                if (cpuWarmupCalls < 0)
                {
                    throw new InvalidDataException($"Negative replay CpuWarmupCalls {cpuWarmupCalls}.");
                }
                if (cpuConsecutiveViolationsToForfeit < 1)
                {
                    throw new InvalidDataException($"Invalid replay CpuConsecutiveViolationsToForfeit {cpuConsecutiveViolationsToForfeit}.");
                }
            }

            if (reader.BaseStream.CanSeek && reader.BaseStream.Position != reader.BaseStream.Length)
            {
                throw new InvalidDataException("Trailing bytes after ValhallaReplayEnvelope payload.");
            }

            return new ValhallaReplayEnvelope(
                verseId,
                verseRev,
                leagueId,
                codeRev,
                catalogRev,
                ontologyDigest,
                scenarioId,
                seed,
                variantTag,
                roster,
                sideBotIds,
                (MatchEndReason)endReasonRaw,
                maxSimSeconds,
                simTime,
                tickCount,
                fixedDt,
                cpuBudgetMs,
                (CpuBudgetPolicy)cpuPolicyRaw,
                hostClass,
                subs,
                cmds,
                digs,
                evts,
                finalDigest,
                cpuWarmupCalls,
                cpuConsecutiveViolationsToForfeit);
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

        private static string ReadBoundedString(BinaryReader reader, int maxBytes, ref long nonSeekableDecodedBytes)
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
            AccountNonSeekableBytes(reader, ref nonSeekableDecodedBytes, byteCount);
            if (reader.BaseStream.CanSeek && byteCount > RemainingBytes(reader))
            {
                throw new EndOfStreamException("String length exceeds remaining stream bytes.");
            }
            byte[] bytes = ReadExactBoundedBytes(reader, byteCount);
            try
            {
                return StrictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException ex)
            {
                throw new InvalidDataException("Invalid UTF-8 byte sequence in replay string.", ex);
            }
        }

        private static void AccountNonSeekableBytes(BinaryReader reader, ref long nonSeekableDecodedBytes, long deltaBytes)
        {
            if (reader.BaseStream.CanSeek)
            {
                return;
            }
            if (deltaBytes < 0 || nonSeekableDecodedBytes > MaxNonSeekableEnvelopeBytes - deltaBytes)
            {
                throw new InvalidDataException(
                    $"Non-seekable ValhallaReplayEnvelope exceeded maximum decoded byte budget ({MaxNonSeekableEnvelopeBytes} bytes).");
            }
            nonSeekableDecodedBytes += deltaBytes;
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
        /// <summary>All metadata, command frames, tick digests, system events, and final digest matched.</summary>
        Match = 0,

        /// <summary>Refused verification because <c>HostClass</c> differed.</summary>
        HostClassMismatch = 1,

        /// <summary>Command frames, system events, tick digests, or final digest diverged.</summary>
        Diverged = 2,

        /// <summary>Match inputs or execution metadata differed.</summary>
        MetadataMismatch = 3,

        /// <summary>Rerun faulted before producing a replay envelope.</summary>
        ReplayUnavailable = 4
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

        /// <summary>Creates a digest, command, or system event stream divergence result.</summary>
        public static ReplayVerifyResult Diverged(long firstDivergentTick, ulong expectedDigest, ulong actualDigest, string? reason = null)
            => new ReplayVerifyResult(ReplayVerifyStatus.Diverged, firstDivergentTick, expectedDigest, actualDigest, null, null, reason);

        /// <summary>Creates a failure result when a rerun faulted and produced no replay envelope.</summary>
        public static ReplayVerifyResult ReplayUnavailable(string reason)
            => new ReplayVerifyResult(ReplayVerifyStatus.ReplayUnavailable, 0L, 0UL, 0UL, null, null, reason);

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
    /// Verifies deterministic replay determinism against a recorded <see cref="ValhallaReplayEnvelope"/> (VHLR v3 (v2 read-compatible)).
    /// </summary>
    public static class ValhallaReplayVerifier
    {
        /// <summary>
        /// Compares <paramref name="actual"/> against <paramref name="expected"/> across every VHLR v3 (v2 read-compatible) field.
        /// </summary>
        public static ReplayVerifyResult Verify(
            ValhallaReplayEnvelope expected,
            ValhallaReplayEnvelope actual)
        {
            if (expected == null) throw new ArgumentNullException(nameof(expected));
            if (actual == null) throw new ArgumentNullException(nameof(actual));

            if (!expected.HostClass.Equals(actual.HostClass))
            {
                return ReplayVerifyResult.HostClassMismatch(expected.HostClass.ToString(), actual.HostClass.ToString());
            }

            if (!string.Equals(expected.VerseId, actual.VerseId, StringComparison.Ordinal))
            {
                return ReplayVerifyResult.MetadataMismatch($"VerseId mismatch: expected '{expected.VerseId}', actual '{actual.VerseId}'.");
            }
            if (expected.VerseRev != actual.VerseRev)
            {
                return ReplayVerifyResult.MetadataMismatch($"VerseRev mismatch: expected {expected.VerseRev}, actual {actual.VerseRev}.");
            }
            if (!string.Equals(expected.LeagueId, actual.LeagueId, StringComparison.Ordinal))
            {
                return ReplayVerifyResult.MetadataMismatch($"LeagueId mismatch: expected '{expected.LeagueId}', actual '{actual.LeagueId}'.");
            }
            if (!string.Equals(expected.CodeRev, actual.CodeRev, StringComparison.Ordinal))
            {
                return ReplayVerifyResult.MetadataMismatch($"CodeRev mismatch: expected '{expected.CodeRev}', actual '{actual.CodeRev}'.");
            }
            if (!string.Equals(expected.CatalogRev, actual.CatalogRev, StringComparison.Ordinal))
            {
                return ReplayVerifyResult.MetadataMismatch($"CatalogRev mismatch: expected '{expected.CatalogRev}', actual '{actual.CatalogRev}'.");
            }
            if (!string.Equals(expected.OntologyDigest, actual.OntologyDigest, StringComparison.Ordinal))
            {
                return ReplayVerifyResult.MetadataMismatch($"OntologyDigest mismatch: expected '{expected.OntologyDigest}', actual '{actual.OntologyDigest}'.");
            }
            if (!string.Equals(expected.ScenarioId, actual.ScenarioId, StringComparison.Ordinal))
            {
                return ReplayVerifyResult.MetadataMismatch($"ScenarioId mismatch: expected '{expected.ScenarioId}', actual '{actual.ScenarioId}'.");
            }
            if (expected.Seed != actual.Seed)
            {
                return ReplayVerifyResult.MetadataMismatch($"Seed mismatch: expected {expected.Seed}, actual {actual.Seed}.");
            }
            if (!string.Equals(expected.VariantTag, actual.VariantTag, StringComparison.Ordinal))
            {
                return ReplayVerifyResult.MetadataMismatch($"VariantTag mismatch: expected '{expected.VariantTag}', actual '{actual.VariantTag}'.");
            }
            if (!expected.Roster.Equals(actual.Roster))
            {
                return ReplayVerifyResult.MetadataMismatch("Roster mismatch.");
            }
            if (expected.SideBotIds.Count != actual.SideBotIds.Count)
            {
                return ReplayVerifyResult.MetadataMismatch("SideBotIds count mismatch.");
            }
            for (int i = 0; i < expected.SideBotIds.Count; i++)
            {
                if (!string.Equals(expected.SideBotIds[i], actual.SideBotIds[i], StringComparison.Ordinal))
                {
                    return ReplayVerifyResult.MetadataMismatch($"SideBotIds[{i}] mismatch.");
                }
            }
            if (expected.EndReason != actual.EndReason)
            {
                return ReplayVerifyResult.MetadataMismatch($"EndReason mismatch: expected {expected.EndReason}, actual {actual.EndReason}.");
            }
            if (!expected.MaxSimSeconds.Equals(actual.MaxSimSeconds))
            {
                return ReplayVerifyResult.MetadataMismatch($"MaxSimSeconds mismatch: expected {expected.MaxSimSeconds}, actual {actual.MaxSimSeconds}.");
            }
            if (!expected.SimTime.Equals(actual.SimTime))
            {
                return ReplayVerifyResult.MetadataMismatch($"SimTime mismatch: expected {expected.SimTime}, actual {actual.SimTime}.");
            }
            if (expected.TickCount != actual.TickCount)
            {
                return ReplayVerifyResult.MetadataMismatch($"TickCount mismatch: expected {expected.TickCount}, actual {actual.TickCount}.");
            }
            if (!expected.FixedDt.Equals(actual.FixedDt))
            {
                return ReplayVerifyResult.MetadataMismatch($"FixedDt mismatch: expected {expected.FixedDt}, actual {actual.FixedDt}.");
            }
            if (!expected.CpuBudgetMs.Equals(actual.CpuBudgetMs))
            {
                return ReplayVerifyResult.MetadataMismatch($"CpuBudgetMs mismatch: expected {expected.CpuBudgetMs}, actual {actual.CpuBudgetMs}.");
            }
            if (expected.CpuPolicy != actual.CpuPolicy)
            {
                return ReplayVerifyResult.MetadataMismatch($"CpuPolicy mismatch: expected {expected.CpuPolicy}, actual {actual.CpuPolicy}.");
            }
            if (expected.CpuWarmupCalls != actual.CpuWarmupCalls)
            {
                return ReplayVerifyResult.MetadataMismatch($"CpuWarmupCalls mismatch: expected {expected.CpuWarmupCalls}, actual {actual.CpuWarmupCalls}.");
            }
            if (expected.CpuConsecutiveViolationsToForfeit != actual.CpuConsecutiveViolationsToForfeit)
            {
                return ReplayVerifyResult.MetadataMismatch($"CpuConsecutiveViolationsToForfeit mismatch: expected {expected.CpuConsecutiveViolationsToForfeit}, actual {actual.CpuConsecutiveViolationsToForfeit}.");
            }

            if (expected.SubmissionHashes.Count != expected.Roster.SideCount)
            {
                return ReplayVerifyResult.MetadataMismatch($"Expected SubmissionHashes count ({expected.SubmissionHashes.Count}) must match Roster.SideCount ({expected.Roster.SideCount}).");
            }
            if (actual.SubmissionHashes.Count != actual.Roster.SideCount)
            {
                return ReplayVerifyResult.MetadataMismatch($"Actual SubmissionHashes count ({actual.SubmissionHashes.Count}) must match Roster.SideCount ({actual.Roster.SideCount}).");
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

            int minEvents = Math.Min(expected.SystemEvents.Count, actual.SystemEvents.Count);
            for (int i = 0; i < minEvents; i++)
            {
                ReplaySystemEvent expEvt = expected.SystemEvents[i];
                ReplaySystemEvent actEvt = actual.SystemEvents[i];
                if (!expEvt.Equals(actEvt))
                {
                    long tick = Math.Min(expEvt.Tick, actEvt.Tick);
                    return ReplayVerifyResult.Diverged(
                        tick,
                        FindDigestAtTick(expected.DigestFrames, tick),
                        FindDigestAtTick(actual.DigestFrames, tick),
                        $"SystemEvent[{i}] mismatch at tick {tick}.");
                }
            }
            if (expected.SystemEvents.Count != actual.SystemEvents.Count)
            {
                long tick = expected.SystemEvents.Count > minEvents
                    ? expected.SystemEvents[minEvents].Tick
                    : actual.SystemEvents[minEvents].Tick;
                return ReplayVerifyResult.Diverged(
                    tick,
                    FindDigestAtTick(expected.DigestFrames, tick),
                    FindDigestAtTick(actual.DigestFrames, tick),
                    $"SystemEvents count mismatch: expected {expected.SystemEvents.Count}, actual {actual.SystemEvents.Count}.");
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
        /// re-runs <paramref name="fixture"/> on <paramref name="host"/>, and verifies commands, system events, and tick digests.
        /// </summary>
        public static ReplayVerifyResult Verify<TBrain>(
            ValhallaReplayEnvelope expected,
            IVerseHost<TBrain> host,
            MatchFixture fixture,
            IReadOnlyList<TBrain> sideBrains,
            IReadOnlyList<string>? submissionHashes = null,
            CancellationToken cancellationToken = default)
        {
            if (expected == null) throw new ArgumentNullException(nameof(expected));
            if (host == null) throw new ArgumentNullException(nameof(host));
            if (fixture == null) throw new ArgumentNullException(nameof(fixture));
            if (sideBrains == null) throw new ArgumentNullException(nameof(sideBrains));

            cancellationToken.ThrowIfCancellationRequested();

            VerseConfig config = host.Config ?? throw new InvalidOperationException("Host Config cannot be null.");
            if (!expected.HostClass.Equals(config.HostClass))
            {
                return ReplayVerifyResult.HostClassMismatch(expected.HostClass.ToString(), config.HostClass.ToString());
            }
            if (!string.Equals(expected.VerseId, config.VerseId, StringComparison.Ordinal))
            {
                return ReplayVerifyResult.MetadataMismatch($"VerseId mismatch: expected '{expected.VerseId}', actual '{config.VerseId}'.");
            }
            if (expected.VerseRev != config.Revision)
            {
                return ReplayVerifyResult.MetadataMismatch($"VerseRev mismatch: expected {expected.VerseRev}, actual {config.Revision}.");
            }
            if (!string.Equals(expected.LeagueId, config.LeagueId, StringComparison.Ordinal))
            {
                return ReplayVerifyResult.MetadataMismatch($"LeagueId mismatch: expected '{expected.LeagueId}', actual '{config.LeagueId}'.");
            }
            if (!string.Equals(expected.CodeRev, config.CodeRev, StringComparison.Ordinal))
            {
                return ReplayVerifyResult.MetadataMismatch($"CodeRev mismatch: expected '{expected.CodeRev}', actual '{config.CodeRev}'.");
            }
            if (!string.Equals(expected.CatalogRev, config.CatalogRev, StringComparison.Ordinal))
            {
                return ReplayVerifyResult.MetadataMismatch($"CatalogRev mismatch: expected '{expected.CatalogRev}', actual '{config.CatalogRev}'.");
            }
            if (!string.Equals(expected.OntologyDigest, config.OntologyDigest, StringComparison.Ordinal))
            {
                return ReplayVerifyResult.MetadataMismatch($"OntologyDigest mismatch: expected '{expected.OntologyDigest}', actual '{config.OntologyDigest}'.");
            }
            if (!expected.Roster.Equals(config.Roster))
            {
                return ReplayVerifyResult.MetadataMismatch("Roster mismatch against host Config.");
            }
            if (fixture.Sides.Length != config.Roster.SideCount)
            {
                return ReplayVerifyResult.MetadataMismatch($"Fixture Sides count ({fixture.Sides.Length}) does not match host Roster.SideCount ({config.Roster.SideCount}).");
            }
            for (int s = 0; s < config.Roster.SideCount; s++)
            {
                if (!fixture.Sides[s].Equals(config.Roster.Sides[s]))
                {
                    return ReplayVerifyResult.MetadataMismatch($"Fixture Sides[{s}] ({fixture.Sides[s].RoleId}x{fixture.Sides[s].UnitCount}) does not match host Roster.Sides[{s}] ({config.Roster.Sides[s].RoleId}x{config.Roster.Sides[s].UnitCount}).");
                }
            }
            if (!expected.MaxSimSeconds.Equals(config.MaxSimSeconds))
            {
                return ReplayVerifyResult.MetadataMismatch($"MaxSimSeconds mismatch: expected {expected.MaxSimSeconds}, actual {config.MaxSimSeconds}.");
            }
            if (!expected.FixedDt.Equals(config.FixedDt))
            {
                return ReplayVerifyResult.MetadataMismatch($"FixedDt mismatch: expected {expected.FixedDt}, actual {config.FixedDt}.");
            }
            if (!expected.CpuBudgetMs.Equals(config.CpuBudgetMs))
            {
                return ReplayVerifyResult.MetadataMismatch($"CpuBudgetMs mismatch: expected {expected.CpuBudgetMs}, actual {config.CpuBudgetMs}.");
            }
            if (expected.CpuPolicy != config.CpuPolicy)
            {
                return ReplayVerifyResult.MetadataMismatch($"CpuPolicy mismatch: expected {expected.CpuPolicy}, actual {config.CpuPolicy}.");
            }
            if (expected.CpuWarmupCalls != config.CpuWarmupCalls)
            {
                return ReplayVerifyResult.MetadataMismatch($"CpuWarmupCalls mismatch: expected {expected.CpuWarmupCalls}, actual {config.CpuWarmupCalls}.");
            }
            if (expected.CpuConsecutiveViolationsToForfeit != config.CpuConsecutiveViolationsToForfeit)
            {
                return ReplayVerifyResult.MetadataMismatch($"CpuConsecutiveViolationsToForfeit mismatch: expected {expected.CpuConsecutiveViolationsToForfeit}, actual {config.CpuConsecutiveViolationsToForfeit}.");
            }
            if (!string.Equals(expected.ScenarioId, fixture.ScenarioId, StringComparison.Ordinal))
            {
                return ReplayVerifyResult.MetadataMismatch($"ScenarioId mismatch: expected '{expected.ScenarioId}', actual '{fixture.ScenarioId}'.");
            }
            if (expected.Seed != fixture.Seed)
            {
                return ReplayVerifyResult.MetadataMismatch($"Seed mismatch: expected {expected.Seed}, actual {fixture.Seed}.");
            }
            if (!string.Equals(expected.VariantTag, fixture.VariantTag, StringComparison.Ordinal))
            {
                return ReplayVerifyResult.MetadataMismatch($"VariantTag mismatch: expected '{expected.VariantTag}', actual '{fixture.VariantTag}'.");
            }
            if (expected.SideBotIds.Count != fixture.SideBotIds.Length)
            {
                return ReplayVerifyResult.MetadataMismatch("SideBotIds count mismatch.");
            }
            for (int i = 0; i < expected.SideBotIds.Count; i++)
            {
                if (!string.Equals(expected.SideBotIds[i], fixture.SideBotIds[i], StringComparison.Ordinal))
                {
                    return ReplayVerifyResult.MetadataMismatch($"SideBotIds[{i}] mismatch.");
                }
            }

            if (expected.SubmissionHashes.Count != config.Roster.SideCount)
            {
                return ReplayVerifyResult.MetadataMismatch($"SubmissionHashes count ({expected.SubmissionHashes.Count}) must match host SideCount ({config.Roster.SideCount}).");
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

            MatchFixtureResult rerun = ValhallaMatchRunner.Run(
                host,
                fixture,
                sideBrains,
                captureReplay: true,
                submissionHashes: effectiveHashes,
                cancellationToken: cancellationToken);

            if (rerun.Replay == null)
            {
                return ReplayVerifyResult.ReplayUnavailable(
                    string.IsNullOrWhiteSpace(rerun.FaultMessage)
                        ? $"Rerun failed to produce a replay envelope (EndReason={rerun.EndReason})."
                        : $"Rerun failed to produce a replay envelope (EndReason={rerun.EndReason}): {rerun.FaultMessage}");
            }

            return Verify(expected, rerun.Replay);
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
