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
            sb.AppendLine($"# Valhalla Benchmark Run: {m.RunId}");
            sb.AppendLine();
            sb.AppendLine($"- **Verse**: `{m.VerseId}` (rev {m.VerseRev}) | **League**: `{m.LeagueId}` | **Track**: `{m.Track}`");
            sb.AppendLine($"- **HostClass**: `{m.HostClass}` | **TimestampUtc**: `{m.TimestampUtc:O}`");
            sb.AppendLine($"- **CodeRev**: `{m.CodeRev}` | **CatalogRev**: `{m.CatalogRev}` | **Ontology**: `{ShortHash(m.OntologyDigest)}`");
            sb.AppendLine($"- **Fixtures**: {m.FixtureCount} ({m.SeedCount} seeds, {m.Mirrors} mirrors) | **CPU Budget**: {FormatDouble(m.CpuBudgetMs, "F2")} ms ({m.CpuPolicy})");
            sb.AppendLine();
            sb.AppendLine("| BotId | Status | Matches | W-L-D | AvgCpuMs | Conservative | Elo | Mu | Sigma |");
            sb.AppendLine("| --- | --- | ---: | --- | ---: | ---: | ---: | ---: | ---: |");

            for (int i = 0; i < result.Leaderboard.Count; i++)
            {
                LeaderboardEntry e = result.Leaderboard[i];
                sb.AppendLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "| {0} | {1} | {2} | {3}-{4}-{5} | {6} | {7} | {8} | {9} | {10} |",
                    EscapeMarkdownCell(e.BotId),
                    e.Status,
                    e.Matches,
                    e.Wins,
                    e.Losses,
                    e.Draws,
                    FormatDouble(e.AvgCpuMs, "F3"),
                    FormatDouble(e.ConservativeScore, "F3"),
                    FormatDouble(e.Elo, "F1"),
                    FormatDouble(e.Mu, "F3"),
                    FormatDouble(e.Sigma, "F3")));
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
                            parts.Add($"{kvp.Key}={FormatDouble(kvp.Value, "G6")}");
                        }
                        sb.AppendLine($"- `{e.BotId}`: {string.Join(", ", parts)}");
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
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value!
                .Replace("\r\n", " ")
                .Replace("\r", " ")
                .Replace("\n", " ")
                .Replace("|", "\\|");
        }

        private static void WriteTextAtomically(string path, string content)
        {
            string fullPath = Path.GetFullPath(path);
            string? directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string tmpPath = Path.Combine(
                directory ?? ".",
                $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllText(tmpPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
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
            sb.AppendLine($"## Submission {report.SubmissionId} ({(report.Verdict.Accepted ? "ACCEPTED" : "REJECTED")})");
            sb.AppendLine();
            sb.AppendLine($"- **RunId**: `{report.RunId}` | **Verse**: `{report.VerseId}` | **League**: `{report.LeagueId}` | **Track**: `{report.Track}`");
            sb.AppendLine($"- **HostClass**: `{report.HostClass}` | **TimestampUtc**: `{report.TimestampUtc:O}`");
            sb.AppendLine($"- **Candidate**: `{report.CandidateBotId}` (`{ShortHash(report.CandidateSourceSha256)}`)");
            sb.AppendLine($"- **Incumbent**: `{report.IncumbentBotId ?? "(none)"}` (`{ShortHash(report.IncumbentSourceSha256)}`)");
            sb.AppendLine($"- **ConservativeLift**: {FormatDouble(report.Verdict.ConservativeLift, "F4")}");
            if (report.Verdict.Reasons.Count > 0)
            {
                sb.AppendLine("- **Reasons**:");
                for (int i = 0; i < report.Verdict.Reasons.Count; i++)
                {
                    sb.AppendLine($"  - {report.Verdict.Reasons[i]}");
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
                    Metrics = SortMetricsOrdinal(e.Metrics)
                });
            }

            var sortedHashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> kvp in result.SubmissionHashesByBotId)
            {
                sortedHashes[kvp.Key] = kvp.Value;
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
                    AnchorBotId = m.AnchorBotId,
                    FixtureCount = m.FixtureCount,
                    SeedCount = m.SeedCount,
                    Mirrors = m.Mirrors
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
            public string? AnchorBotId { get; set; }
            public int FixtureCount { get; set; }
            public int SeedCount { get; set; }
            public int Mirrors { get; set; }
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
