using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GameCult.Valhalla
{
    /// <summary>
    /// JSON converter emitting RFC 8259 <c>null</c> for non-finite <see cref="double"/> values (<c>NaN</c>, <c>Infinity</c>).
    /// </summary>
    public sealed class FiniteSafeDoubleJsonConverter : JsonConverter<double>
    {
        /// <inheritdoc />
        public override double Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null)
            {
                return double.NaN;
            }
            return reader.GetDouble();
        }

        /// <inheritdoc />
        public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options)
        {
            if (double.IsFinite(value))
            {
                writer.WriteNumberValue(value);
            }
            else
            {
                writer.WriteNullValue();
            }
        }
    }

    /// <summary>
    /// Deterministic RFC 8259 JSON, NDJSON telemetry, and Markdown report exporter for Valhalla runs and submissions.
    /// </summary>
    public static class BenchmarkReportWriter
    {
        private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions(indented: true);
        private static readonly JsonSerializerOptions NdjsonOptions = CreateJsonOptions(indented: false);

        private static JsonSerializerOptions CreateJsonOptions(bool indented)
        {
            var opts = new JsonSerializerOptions
            {
                WriteIndented = indented,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            };
            opts.Converters.Add(new JsonStringEnumConverter());
            opts.Converters.Add(new FiniteSafeDoubleJsonConverter());
            return opts;
        }

        /// <summary>Formats a <see cref="BenchmarkRunResult"/> as human-readable Markdown with Ordinal-sorted metrics.</summary>
        public static string FormatMarkdown(BenchmarkRunResult result)
        {
            if (result == null) throw new ArgumentNullException(nameof(result));
            BenchmarkRunMetadata m = result.Metadata;
            var sb = new StringBuilder();
            sb.AppendLine($"# Valhalla Benchmark Run: {EscapeMarkdownText(m.RunId)}");
            sb.AppendLine();
            sb.AppendLine($"- **Verse**: {FormatInlineCode(m.VerseId)} (rev {m.VerseRev}) | **League**: {FormatInlineCode(m.LeagueId)} | **Track**: {FormatInlineCode(m.Track.ToString())}");
            sb.AppendLine($"- **HostClass**: {FormatInlineCode(m.HostClass.ToString())} | **TimestampUtc**: `{m.TimestampUtc:O}`");
            sb.AppendLine($"- **CodeRev**: {FormatInlineCode(m.CodeRev)} | **CatalogRev**: {FormatInlineCode(m.CatalogRev)} | **Ontology**: {FormatInlineCode(ShortHash(m.OntologyDigest))}");
            sb.AppendLine($"- **Fixtures**: {m.FixtureCount} ({m.SeedCount} seeds, {m.Mirrors} mirrors) | **CPU Budget**: {FormatDouble(m.CpuBudgetMs, "F2")} ms ({m.CpuPolicy}, warmup={m.CpuWarmupCalls}, consecutive={m.CpuConsecutiveViolationsToForfeit})");
            sb.AppendLine();
            sb.AppendLine("| BotId | Status | Matches | W-L-D | Disqualified | Faulted | AvgCpuMs | Conservative | Elo | Mu | Sigma |");
            sb.AppendLine("| --- | --- | ---: | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");

            for (int i = 0; i < result.Leaderboard.Count; i++)
            {
                LeaderboardEntry e = result.Leaderboard[i];
                sb.AppendLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "| {0} | {1} | {2} | {3}-{4}-{5} | {6} | {7} | {8} | {9} | {10} | {11} | {12} |",
                    EscapeMarkdownCell(e.BotId),
                    e.Status,
                    e.Matches,
                    e.Wins,
                    e.Losses,
                    e.Draws,
                    e.Disqualified,
                    e.Faulted,
                    FormatDouble(e.AvgCpuMs, "F3"),
                    FormatDouble(e.ConservativeScore, "F3"),
                    FormatDouble(e.Elo, "F1"),
                    FormatDouble(e.Mu, "F3"),
                    FormatDouble(e.Sigma, "F3")));
            }

            if (result.Warnings.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## Warnings");
                for (int i = 0; i < result.Warnings.Count; i++)
                {
                    sb.AppendLine($"- {EscapeMarkdownText(result.Warnings[i])}");
                }
            }

            if (result.Leaderboard.Count > 0)
            {
                var allKeys = new SortedSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < result.Leaderboard.Count; i++)
                {
                    foreach (string k in result.Leaderboard[i].Metrics.Keys)
                    {
                        allKeys.Add(k);
                    }
                }
                if (allKeys.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("## Aggregated Metrics");
                    for (int i = 0; i < result.Leaderboard.Count; i++)
                    {
                        LeaderboardEntry e = result.Leaderboard[i];
                        var sorted = SortMetricsOrdinal(e.Metrics);
                        if (sorted.Count == 0) continue;
                        var parts = new List<string>(sorted.Count);
                        foreach (KeyValuePair<string, double> kvp in sorted)
                        {
                            parts.Add($"{EscapeMarkdownText(kvp.Key)}={FormatDouble(kvp.Value, "G6")}");
                        }
                        sb.AppendLine($"- {FormatInlineCode(e.BotId)}: {string.Join(", ", parts)}");
                    }
                }
            }

            return sb.ToString();
        }

        /// <summary>Formats a <see cref="BenchmarkRunResult"/> as indented RFC 8259 JSON with Ordinal-sorted metrics.</summary>
        public static string FormatJson(BenchmarkRunResult result)
        {
            if (result == null) throw new ArgumentNullException(nameof(result));
            var dto = BuildRunReportDto(result);
            return JsonSerializer.Serialize(dto, JsonOptions);
        }

        /// <summary>Writes <see cref="FormatJson"/> to <paramref name="path"/> atomically as UTF-8 without BOM.</summary>
        public static void WriteJson(BenchmarkRunResult result, string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Path cannot be null or whitespace.", nameof(path));
            string json = FormatJson(result);
            WriteTextAtomically(path, json);
        }

        /// <summary>Formats per-fixture, per-side telemetry rows as NDJSON.</summary>
        public static string FormatTelemetryNdjson(BenchmarkRunResult result)
        {
            if (result == null) throw new ArgumentNullException(nameof(result));
            var sb = new StringBuilder();
            for (int i = 0; i < result.Fixtures.Count; i++)
            {
                MatchFixtureResult fx = result.Fixtures[i];
                for (int s = 0; s < fx.SideResults.Count; s++)
                {
                    SideMatchResult sr = fx.SideResults[s];
                    double avgCpuMs = sr.DecisionCalls > 0
                        ? (sr.DecisionStopwatchTicks * 1000.0 / Stopwatch.Frequency) / sr.DecisionCalls
                        : 0.0;
                    var row = new TelemetryRowDto
                    {
                        FixtureIndex = fx.Fixture.FixtureIndex,
                        SideId = sr.SideId,
                        RoleId = sr.RoleId,
                        UnitCount = sr.UnitCount,
                        ScenarioId = fx.Fixture.ScenarioId,
                        Seed = fx.Fixture.Seed,
                        VariantTag = fx.Fixture.VariantTag,
                        BotId = sr.BotId,
                        Rank = sr.Rank,
                        EndReason = fx.EndReason,
                        Disqualified = sr.Disqualified,
                        Faulted = sr.Faulted,
                        DecisionCalls = sr.DecisionCalls,
                        AvgCpuMs = avgCpuMs,
                        MaxCpuMs = sr.MaxDecisionMs,
                        Metrics = SortMetricsOrdinal(sr.Metrics)
                    };
                    sb.AppendLine(JsonSerializer.Serialize(row, NdjsonOptions));
                }
            }
            return sb.ToString();
        }

        /// <summary>Writes <see cref="FormatTelemetryNdjson"/> to <paramref name="path"/> atomically as UTF-8 without BOM.</summary>
        public static void WriteTelemetryNdjson(BenchmarkRunResult result, string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Path cannot be null or whitespace.", nameof(path));
            string ndjson = FormatTelemetryNdjson(result);
            WriteTextAtomically(path, ndjson);
        }

        private static string EscapeMarkdownCell(string? value)
            => EscapeMarkdownText(value);

        private static string EscapeMarkdownText(string? value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value!
                .Replace("\\", "\\\\")
                .Replace("\r\n", " ")
                .Replace("\r", " ")
                .Replace("\n", " ")
                .Replace("&", "&amp;")
                .Replace("<", "&lt;")
                .Replace(">", "&gt;")
                .Replace("[", "\\[")
                .Replace("]", "\\]")
                .Replace("|", "\\|")
                .Replace("`", "\\`");
        }

        private static string FormatInlineCode(string? value)
        {
            string sanitized = string.IsNullOrEmpty(value)
                ? string.Empty
                : value!.Replace("\r\n", " ").Replace("\r", " ").Replace("\n", " ");

            int maxRun = 0;
            int currentRun = 0;
            for (int i = 0; i < sanitized.Length; i++)
            {
                if (sanitized[i] == '`')
                {
                    currentRun++;
                    if (currentRun > maxRun) maxRun = currentRun;
                }
                else
                {
                    currentRun = 0;
                }
            }

            string fence = new string('`', maxRun + 1);
            bool pad = sanitized.Length > 0 && (sanitized[0] == '`' || sanitized[sanitized.Length - 1] == '`');
            return pad ? $"{fence} {sanitized} {fence}" : $"{fence}{sanitized}{fence}";
        }

        private static void WriteTextAtomically(string path, string content)
        {
            string fullPath = Path.GetFullPath(path);
            string? directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            byte[] utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content);
            string tmpPath = Path.Combine(
                directory ?? ".",
                $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
            try
            {
                using (var fs = new FileStream(
                    tmpPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 4096,
                    FileOptions.WriteThrough))
                {
                    fs.Write(utf8, 0, utf8.Length);
                    fs.Flush(flushToDisk: true);
                }

                if (File.Exists(fullPath))
                {
                    File.Replace(tmpPath, fullPath, destinationBackupFileName: null);
                }
                else
                {
                    try
                    {
                        File.Move(tmpPath, fullPath);
                    }
                    catch (IOException) when (File.Exists(fullPath))
                    {
                        File.Replace(tmpPath, fullPath, destinationBackupFileName: null);
                    }
                }
            }
            finally
            {
                if (File.Exists(tmpPath))
                {
                    try
                    {
                        File.Delete(tmpPath);
                    }
                    catch
                    {
                    }
                }
            }
        }

        /// <summary>Formats a concise Markdown card for a <see cref="BenchmarkSubmissionReport"/>.</summary>
        public static string FormatSubmissionCardMarkdown(BenchmarkSubmissionReport report)
        {
            if (report == null) throw new ArgumentNullException(nameof(report));
            var sb = new StringBuilder();
            sb.AppendLine($"## Submission {EscapeMarkdownText(report.SubmissionId)} ({(report.Verdict.Accepted ? "ACCEPTED" : "REJECTED")})");
            sb.AppendLine();
            sb.AppendLine($"- **RunId**: {FormatInlineCode(report.RunId)} | **Verse**: {FormatInlineCode(report.VerseId)} | **League**: {FormatInlineCode(report.LeagueId)} | **Track**: {FormatInlineCode(report.Track.ToString())}");
            sb.AppendLine($"- **HostClass**: {FormatInlineCode(report.HostClass.ToString())} | **TimestampUtc**: `{report.TimestampUtc:O}`");
            sb.AppendLine($"- **Candidate**: {FormatInlineCode(report.CandidateBotId)} (`{ShortHash(report.CandidateSourceSha256)}`)");
            sb.AppendLine($"- **Incumbent**: {(report.IncumbentBotId == null ? "`(none)`" : FormatInlineCode(report.IncumbentBotId))} (`{ShortHash(report.IncumbentSourceSha256)}`)");
            sb.AppendLine($"- **ConservativeLift**: {FormatDouble(report.Verdict.ConservativeLift, "F4")}");
            if (report.Verdict.Reasons.Count > 0)
            {
                sb.AppendLine("- **Reasons**:");
                for (int i = 0; i < report.Verdict.Reasons.Count; i++)
                {
                    sb.AppendLine($"  - {EscapeMarkdownText(report.Verdict.Reasons[i])}");
                }
            }
            return sb.ToString();
        }

        private static string ShortHash(string? hash)
        {
            if (string.IsNullOrWhiteSpace(hash)) return "-";
            return hash!.Length <= 12 ? hash : hash.Substring(0, 12);
        }

        private static string FormatDouble(double value, string format)
            => double.IsFinite(value) ? value.ToString(format, CultureInfo.InvariantCulture) : "-";

        private static SortedDictionary<string, double> SortMetricsOrdinal(IReadOnlyDictionary<string, double> metrics)
        {
            var sorted = new SortedDictionary<string, double>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, double> kvp in metrics)
            {
                sorted[kvp.Key] = kvp.Value;
            }
            return sorted;
        }

        private static RunReportDto BuildRunReportDto(BenchmarkRunResult result)
        {
            BenchmarkRunMetadata m = result.Metadata;
            var lb = new List<LeaderboardDto>(result.Leaderboard.Count);
            for (int i = 0; i < result.Leaderboard.Count; i++)
            {
                LeaderboardEntry e = result.Leaderboard[i];
                var sortedRoles = new SortedDictionary<string, int>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, int> kvp in e.RoleCounts)
                {
                    sortedRoles[kvp.Key] = kvp.Value;
                }
                lb.Add(new LeaderboardDto
                {
                    BotId = e.BotId,
                    ArchitectureId = e.ArchitectureId,
                    StrategyId = e.StrategyId,
                    SourceKind = e.SourceKind,
                    SourceSha256 = e.SourceSha256,
                    Status = e.Status,
                    Matches = e.Matches,
                    Wins = e.Wins,
                    Losses = e.Losses,
                    Draws = e.Draws,
                    Disqualified = e.Disqualified,
                    Faulted = e.Faulted,
                    DecisionCalls = e.DecisionCalls,
                    AvgCpuMs = e.AvgCpuMs,
                    MaxCpuMs = e.MaxCpuMs,
                    ConservativeScore = e.ConservativeScore,
                    Elo = e.Elo,
                    Mu = e.Mu,
                    Sigma = e.Sigma,
                    RoleCounts = sortedRoles,
                    Metrics = SortMetricsOrdinal(e.Metrics),
                    OntologyDigest = e.OntologyDigest
                });
            }

            var sortedHashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> kvp in result.SubmissionHashesByBotId)
            {
                sortedHashes[kvp.Key] = kvp.Value;
            }

            var rosterSides = new List<SideSpecDto>(m.Roster.Sides.Count);
            for (int i = 0; i < m.Roster.Sides.Count; i++)
            {
                SideSpec side = m.Roster.Sides[i];
                rosterSides.Add(new SideSpecDto
                {
                    RoleId = side.RoleId,
                    UnitCount = side.UnitCount
                });
            }

            return new RunReportDto
            {
                Metadata = new RunMetadataDto
                {
                    RunId = m.RunId,
                    TimestampUtc = m.TimestampUtc,
                    Track = m.Track,
                    VerseId = m.VerseId,
                    LeagueId = m.LeagueId,
                    VerseRev = m.VerseRev,
                    CodeRev = m.CodeRev,
                    CatalogRev = m.CatalogRev,
                    OntologyDigest = m.OntologyDigest,
                    HostClass = m.HostClass.ToString(),
                    CpuBudgetMs = m.CpuBudgetMs,
                    CpuPolicy = m.CpuPolicy,
                    Roster = new RosterDto
                    {
                        SideCount = m.Roster.SideCount,
                        TotalUnits = m.Roster.TotalUnits,
                        IsSymmetric = m.Roster.IsSymmetric,
                        DistinctRoles = m.Roster.DistinctRoles,
                        Sides = rosterSides
                    },
                    AnchorBotId = m.AnchorBotId,
                    FixtureCount = m.FixtureCount,
                    SeedCount = m.SeedCount,
                    Mirrors = m.Mirrors,
                    CpuWarmupCalls = m.CpuWarmupCalls,
                    CpuConsecutiveViolationsToForfeit = m.CpuConsecutiveViolationsToForfeit,
                    OpenSkillConfig = m.OpenSkillConfig
                },
                Leaderboard = lb,
                SubmissionHashesByBotId = sortedHashes,
                Warnings = result.Warnings
            };
        }

        private sealed class RunReportDto
        {
            public RunMetadataDto Metadata { get; set; } = default!;
            public List<LeaderboardDto> Leaderboard { get; set; } = default!;
            public SortedDictionary<string, string> SubmissionHashesByBotId { get; set; } = default!;
            public IReadOnlyList<string> Warnings { get; set; } = default!;
        }

        private sealed class RunMetadataDto
        {
            public string RunId { get; set; } = "";
            public DateTimeOffset TimestampUtc { get; set; }
            public BenchmarkTrack Track { get; set; }
            public string VerseId { get; set; } = "";
            public string LeagueId { get; set; } = "";
            public int VerseRev { get; set; }
            public string CodeRev { get; set; } = "";
            public string CatalogRev { get; set; } = "";
            public string OntologyDigest { get; set; } = "";
            public string HostClass { get; set; } = "";
            public double CpuBudgetMs { get; set; }
            public CpuBudgetPolicy CpuPolicy { get; set; }
            public RosterDto Roster { get; set; } = default!;
            public string? AnchorBotId { get; set; }
            public int FixtureCount { get; set; }
            public int SeedCount { get; set; }
            public int Mirrors { get; set; }
            public int CpuWarmupCalls { get; set; }
            public int CpuConsecutiveViolationsToForfeit { get; set; }
            public OpenSkillConfig? OpenSkillConfig { get; set; }
        }

        private sealed class RosterDto
        {
            public int SideCount { get; set; }
            public int TotalUnits { get; set; }
            public bool IsSymmetric { get; set; }
            public IReadOnlyList<string> DistinctRoles { get; set; } = default!;
            public List<SideSpecDto> Sides { get; set; } = default!;
        }

        private sealed class SideSpecDto
        {
            public string RoleId { get; set; } = "";
            public int UnitCount { get; set; }
        }

        private sealed class LeaderboardDto
        {
            public string BotId { get; set; } = "";
            public string ArchitectureId { get; set; } = "";
            public string StrategyId { get; set; } = "";
            public SubmissionKind SourceKind { get; set; }
            public string SourceSha256 { get; set; } = "";
            public CompetitorStatus Status { get; set; }
            public int Matches { get; set; }
            public int Wins { get; set; }
            public int Losses { get; set; }
            public int Draws { get; set; }
            public int Disqualified { get; set; }
            public int Faulted { get; set; }
            public long DecisionCalls { get; set; }
            public double AvgCpuMs { get; set; }
            public double MaxCpuMs { get; set; }
            public double ConservativeScore { get; set; }
            public double Elo { get; set; }
            public double Mu { get; set; }
            public double Sigma { get; set; }
            public SortedDictionary<string, int> RoleCounts { get; set; } = default!;
            public SortedDictionary<string, double> Metrics { get; set; } = default!;
            public string? OntologyDigest { get; set; }
        }

        private sealed class TelemetryRowDto
        {
            public int FixtureIndex { get; set; }
            public int SideId { get; set; }
            public string RoleId { get; set; } = "";
            public int UnitCount { get; set; }
            public string ScenarioId { get; set; } = "";
            public int Seed { get; set; }
            public string VariantTag { get; set; } = "";
            public string BotId { get; set; } = "";
            public int Rank { get; set; }
            public MatchEndReason EndReason { get; set; }
            public bool Disqualified { get; set; }
            public bool Faulted { get; set; }
            public long DecisionCalls { get; set; }
            public double AvgCpuMs { get; set; }
            public double MaxCpuMs { get; set; }
            public SortedDictionary<string, double> Metrics { get; set; } = default!;
        }
    }
}
