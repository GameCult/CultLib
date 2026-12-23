using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GameCult.Valhalla
{
    /// <summary>
    /// Export-only formatter and file writer for Valhalla benchmark runs, slot telemetry NDJSON, and submission cards.
    /// </summary>
    public static class BenchmarkReportWriter
    {
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter() }
        };

        private static readonly JsonSerializerOptions CompactJsonOptions = new JsonSerializerOptions
        {
            WriteIndented = false,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter() }
        };

        /// <summary>
        /// Formats <paramref name="run"/> as a human-readable Markdown leaderboard and completion report.
        /// </summary>
        public static string FormatMarkdown(BenchmarkRunResult run)
        {
            if (run == null) throw new ArgumentNullException(nameof(run));

            var sb = new StringBuilder(2048);
            BenchmarkRunMetadata m = run.Metadata;
            string scenarioLabel = string.IsNullOrWhiteSpace(m.ScenarioFilter) ? "all" : m.ScenarioFilter!;

            sb.AppendFormat(
                CultureInfo.InvariantCulture,
                "# Valhalla Benchmark Report — verse `{0}` | run `{1}` | suite `{2}` | mode `{3}` | scenario `{4}`",
                m.VerseId,
                m.RunId,
                m.Suite,
                m.Mode,
                scenarioLabel).AppendLine();

            sb.AppendFormat(
                CultureInfo.InvariantCulture,
                "- Fixtures: `{0}` | Threads: `{1}` | Elapsed: `{2:F2}s` | Throughput: `{3:F2} matches/sec` | CPU budget: `{4:F2} ms/tick` | StrictCpu: `{5}`",
                run.Fixtures.Count,
                m.Threads,
                m.ElapsedSec,
                m.MatchesPerSec,
                m.CpuBudgetMs,
                m.StrictCpu).AppendLine();

            AppendCompletionHeaderLines(sb, run.Fixtures);

            if (run.Warnings.Count > 0)
            {
                sb.AppendLine();
                for (int i = 0; i < run.Warnings.Count; i++)
                {
                    sb.Append("**! ").Append(run.Warnings[i]).AppendLine("**");
                }
            }

            List<string> metricColumns = CollectSortedMetricKeys(run.Leaderboard);

            sb.AppendLine();
            sb.Append("| Rank | BotId | Arch | Strat | Elo (±95%) | Cons(u-3s) | Mu | Sigma | Matches | Win% | AvgPlace | CpuMs/Tick | MaxTickMs | WorstSeed | Status |");
            for (int i = 0; i < metricColumns.Count; i++)
            {
                sb.Append(' ').Append(metricColumns[i]).Append(" |");
            }
            sb.AppendLine();

            sb.Append("|---:|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|---|");
            for (int i = 0; i < metricColumns.Count; i++)
            {
                sb.Append("---:|");
            }
            sb.AppendLine();

            for (int i = 0; i < run.Leaderboard.Count; i++)
            {
                LeaderboardEntry e = run.Leaderboard[i];
                string eloStr = string.Format(CultureInfo.InvariantCulture, "{0:F1} (±{1:F1})", e.Elo, e.Uncertainty95);
                sb.AppendFormat(
                    CultureInfo.InvariantCulture,
                    "| {0} | {1} | {2} | {3} | {4} | {5:F2} | {6:F2} | {7:F2} | {8} | {9:F1}% | {10:F2} | {11:F4} | {12:F4} | {13} | {14} |",
                    e.Rank,
                    e.BotId,
                    e.ArchitectureId,
                    e.StrategyId,
                    eloStr,
                    e.ConservativeScore,
                    e.Mu,
                    e.Sigma,
                    e.Matches,
                    e.WinPct,
                    e.AvgPlace,
                    e.AvgCpuMsPerTick,
                    e.MaxTickMs,
                    e.WorstSeed,
                    e.Status);

                for (int k = 0; k < metricColumns.Count; k++)
                {
                    if (e.Metrics.TryGetValue(metricColumns[k], out double val))
                    {
                        sb.AppendFormat(CultureInfo.InvariantCulture, " {0:F3} |", val);
                    }
                    else
                    {
                        sb.Append(" - |");
                    }
                }
                sb.AppendLine();
            }

            return sb.ToString();
        }

        /// <summary>
        /// Serializes <paramref name="run"/> as indented camelCase JSON.
        /// </summary>
        public static string FormatJson(BenchmarkRunResult run)
        {
            if (run == null) throw new ArgumentNullException(nameof(run));

            var payload = new
            {
                metadata = run.Metadata,
                warnings = run.Warnings,
                leaderboard = run.Leaderboard,
                fixtures = BuildFixtureSummaries(run.Fixtures)
            };

            return JsonSerializer.Serialize(payload, JsonOptions);
        }

        /// <summary>
        /// Writes <see cref="FormatJson"/> to <paramref name="outputPath"/> and returns the resolved full path.
        /// </summary>
        public static string WriteJson(BenchmarkRunResult run, string outputPath)
        {
            if (run == null) throw new ArgumentNullException(nameof(run));
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                throw new ArgumentException("Output path cannot be null or whitespace.", nameof(outputPath));
            }

            string fullPath = Path.GetFullPath(outputPath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(fullPath, FormatJson(run), Utf8NoBom);
            return fullPath;
        }

        /// <summary>
        /// Formats <paramref name="rows"/> as newline-delimited camelCase JSON (NDJSON).
        /// </summary>
        public static string FormatTelemetryNdjson(IReadOnlyList<MatchSlotTelemetryRow> rows)
        {
            if (rows == null) throw new ArgumentNullException(nameof(rows));

            var sb = new StringBuilder(rows.Count * 256);
            for (int i = 0; i < rows.Count; i++)
            {
                sb.AppendLine(JsonSerializer.Serialize(rows[i], CompactJsonOptions));
            }
            return sb.ToString();
        }

        /// <summary>
        /// Writes <paramref name="rows"/> as NDJSON to <paramref name="outputPath"/> and returns the resolved full path.
        /// </summary>
        public static string WriteTelemetryNdjson(IReadOnlyList<MatchSlotTelemetryRow> rows, string outputPath)
        {
            if (rows == null) throw new ArgumentNullException(nameof(rows));
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                throw new ArgumentException("Output path cannot be null or whitespace.", nameof(outputPath));
            }

            string fullPath = Path.GetFullPath(outputPath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using (var writer = new StreamWriter(fullPath, append: false, encoding: Utf8NoBom))
            {
                for (int i = 0; i < rows.Count; i++)
                {
                    writer.WriteLine(JsonSerializer.Serialize(rows[i], CompactJsonOptions));
                }
            }
            return fullPath;
        }

        /// <summary>
        /// Formats a Markdown submission summary card for <paramref name="report"/> and optional <paramref name="runResult"/>.
        /// </summary>
        public static string FormatSubmissionCardMarkdown(BenchmarkSubmissionReport report, BenchmarkRunResult? runResult = null)
        {
            if (report == null) throw new ArgumentNullException(nameof(report));

            string shaPreview = report.SourceSha256.Length > 16
                ? report.SourceSha256.Substring(0, 16) + "..."
                : report.SourceSha256;

            var sb = new StringBuilder(2048);
            sb.AppendFormat(
                CultureInfo.InvariantCulture,
                "# Valhalla Submission Card — `{0}` (`{1}`)",
                report.BotId,
                report.VerseId).AppendLine();
            sb.AppendLine();
            sb.AppendFormat(CultureInfo.InvariantCulture, "- **Submission ID:** `{0}`", report.SubmissionId).AppendLine();
            sb.AppendFormat(
                CultureInfo.InvariantCulture,
                "- **Track:** `{0}` | **Suite:** `{1}` | **Source:** `{2}` (`sha256 {3}`)",
                report.Track,
                report.Suite,
                report.SourceKind,
                shaPreview).AppendLine();
            sb.AppendFormat(
                CultureInfo.InvariantCulture,
                "- **Result:** Rank **#{0}/{1}** | **Elo:** `{2:F1} (±{3:F1})` | **Cons(u-3s):** `{4:F2}` | **Win:** `{5:F1}%` | **AvgPlace:** `{6:F2}` | **CPU:** `{7:F4} ms/tick` (`{8}`)",
                report.Rank,
                report.TotalCompetitors,
                report.Elo,
                report.Uncertainty95,
                report.ConservativeScore,
                report.WinPct,
                report.AvgPlace,
                report.AvgCpuMsPerTick,
                report.Status).AppendLine();

            if (report.Metrics.Count > 0)
            {
                var keys = new List<string>(report.Metrics.Keys);
                keys.Sort(StringComparer.Ordinal);
                sb.Append("- **Metrics:** ");
                for (int i = 0; i < keys.Count; i++)
                {
                    if (i > 0) sb.Append(" | ");
                    sb.AppendFormat(CultureInfo.InvariantCulture, "{0} `{1:F3}`", keys[i], report.Metrics[keys[i]]);
                }
                sb.AppendLine();
            }

            if (runResult != null)
            {
                sb.AppendLine();
                sb.Append(FormatMarkdown(runResult));
            }

            return sb.ToString();
        }

        private static List<string> CollectSortedMetricKeys(IReadOnlyList<LeaderboardEntry> entries)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var keys = new List<string>();
            for (int i = 0; i < entries.Count; i++)
            {
                foreach (string key in entries[i].Metrics.Keys)
                {
                    if (seen.Add(key))
                    {
                        keys.Add(key);
                    }
                }
            }
            keys.Sort(StringComparer.Ordinal);
            return keys;
        }

        private static void AppendCompletionHeaderLines(StringBuilder sb, IReadOnlyList<MatchFixtureResult> fixtures)
        {
            if (fixtures.Count == 0)
            {
                return;
            }

            var totals = new Dictionary<string, int>(StringComparer.Ordinal);
            var completed = new Dictionary<string, int>(StringComparer.Ordinal);

            for (int i = 0; i < fixtures.Count; i++)
            {
                MatchFixtureResult fx = fixtures[i];
                string sid = fx.Fixture.ScenarioId;
                totals.TryGetValue(sid, out int t);
                totals[sid] = t + 1;
                if (fx.EndReason == MatchEndReason.Completed)
                {
                    completed.TryGetValue(sid, out int c);
                    completed[sid] = c + 1;
                }
            }

            var scenarioIds = new List<string>(totals.Keys);
            scenarioIds.Sort(StringComparer.Ordinal);

            for (int i = 0; i < scenarioIds.Count; i++)
            {
                string sid = scenarioIds[i];
                int total = totals[sid];
                completed.TryGetValue(sid, out int done);
                double pct = total > 0 ? (100.0 * done) / total : 0.0;
                sb.AppendFormat(
                    CultureInfo.InvariantCulture,
                    "- Completion ({0}): `{1}/{2}` (`{3:F1}%`)",
                    sid,
                    done,
                    total,
                    pct).AppendLine();
            }
        }

        private static List<object> BuildFixtureSummaries(IReadOnlyList<MatchFixtureResult> fixtures)
        {
            var list = new List<object>(fixtures.Count);
            for (int i = 0; i < fixtures.Count; i++)
            {
                MatchFixtureResult f = fixtures[i];
                var slots = new List<object>(f.SlotResults.Count);
                for (int s = 0; s < f.SlotResults.Count; s++)
                {
                    SlotMatchResult sr = f.SlotResults[s];
                    slots.Add(new
                    {
                        slotId = sr.SlotId,
                        botId = sr.BotId,
                        rank = sr.Rank,
                        disqualified = sr.Disqualified,
                        faulted = sr.Faulted,
                        decisionCalls = sr.DecisionCalls,
                        maxDecisionMs = sr.MaxDecisionMs,
                        metrics = sr.Metrics
                    });
                }

                list.Add(new
                {
                    fixtureIndex = f.Fixture.FixtureIndex,
                    scenarioId = f.Fixture.ScenarioId,
                    seed = f.Fixture.Seed,
                    squadSize = f.Fixture.SquadSize,
                    variantTag = f.Fixture.VariantTag,
                    simTime = f.SimTime,
                    tickCount = f.TickCount,
                    finalDigest = f.FinalDigest,
                    endReason = f.EndReason.ToString(),
                    slotResults = slots
                });
            }
            return list;
        }
    }
}
