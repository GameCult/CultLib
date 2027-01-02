using System;
using System.Collections.Generic;
using System.Globalization;
using GameCult.Einherjar;
using GameCult.Einherjar.Policy;

namespace GameCult.Valhalla.Host.Einherjar
{
    /// <summary>
    /// Compiled Tier-1 Pythonic Policy DSL artifact paired with its canonical source and ontology digests.
    /// </summary>
    public sealed class PolicySubmissionResult
    {
        /// <summary>Compiled Einherjar policy bytecode.</summary>
        public CompiledPolicy Policy { get; }

        /// <summary>Canonical 64-character lowercase SHA-256 hex digest of the DSL UTF-8 source.</summary>
        public string SourceSha256 { get; }

        /// <summary>
        /// Canonical 64-character lowercase SHA-256 hex digest of the target <see cref="SmartObjectOntology"/>,
        /// or <see cref="string.Empty"/> when compiled without an ontology.
        /// </summary>
        public string OntologyDigest { get; }

        /// <summary>Initializes a <see cref="PolicySubmissionResult"/>.</summary>
        public PolicySubmissionResult(CompiledPolicy policy, string sourceSha256, string ontologyDigest)
        {
            Policy = policy ?? throw new ArgumentNullException(nameof(policy));
            SourceSha256 = sourceSha256 ?? throw new ArgumentNullException(nameof(sourceSha256));
            OntologyDigest = ontologyDigest ?? throw new ArgumentNullException(nameof(ontologyDigest));
        }
    }

    /// <summary>
    /// <c>netstandard2.1</c> Tier-1 Pythonic Policy DSL compiler bridge for Valhalla hosts.
    /// </summary>
    public static class ValhallaPolicyDslCompiler
    {
        /// <summary>
        /// Compiles Pythonic Policy DSL <paramref name="source"/> via <see cref="PythonicPolicyParser.TryCompile"/>
        /// and computes <see cref="BotEntryMeta.ComputePolicyDslHash"/> and <see cref="SmartObjectOntology.ComputeCanonicalDigest"/>
        /// strictly on compilation success.
        /// </summary>
        public static bool TryCompilePolicyDsl(
            string? source,
            out PolicySubmissionResult? result,
            out PolicyCompileError error,
            SmartObjectOntology? ontology = null)
        {
            if (!PythonicPolicyParser.TryCompile(source, out CompiledPolicy compiled, out error, ontology))
            {
                result = null;
                return false;
            }

            if (TryFindNumericAffordanceLiteral(source!, out error))
            {
                result = null;
                return false;
            }

            if (!ValidateCompiledAffordanceHandles(compiled, ontology, out error))
            {
                result = null;
                return false;
            }

            string sourceSha256 = BotEntryMeta.ComputePolicyDslHash(source!);
            string ontologyDigest = ontology == null ? string.Empty : ontology.ComputeCanonicalDigest();
            result = new PolicySubmissionResult(compiled, sourceSha256, ontologyDigest);
            return true;
        }

        private static bool ValidateCompiledAffordanceHandles(
            CompiledPolicy compiled,
            SmartObjectOntology? ontology,
            out PolicyCompileError error)
        {
            for (int i = 0; i < compiled.Branches.Length; i++)
            {
                CompiledPolicyBranch branch = compiled.Branches[i];
                if (!branch.IsLeaf)
                {
                    continue;
                }

                AffordanceHandle handle = branch.Action.Affordance;
                bool isNonDefault = handle.OntologyId != 0u || handle.ArchetypeId != 0 || handle.AffordanceIndex != 0;
                if (!isNonDefault)
                {
                    continue;
                }

                if (ontology == null)
                {
                    error = new PolicyCompileError(
                        $"Branch '{branch.Name}' specifies an AffordanceHandle without a bound SmartObjectOntology; raw affordance handles are disallowed.",
                        $"branch[{branch.Name}].action.affordance");
                    return false;
                }

                if (handle.OntologyId != ontology.OntologyId)
                {
                    error = new PolicyCompileError(
                        $"Branch '{branch.Name}' AffordanceHandle OntologyId {handle.OntologyId} does not match target ontology OntologyId {ontology.OntologyId}.",
                        $"branch[{branch.Name}].action.affordance");
                    return false;
                }
            }

            error = default;
            return true;
        }

        private static bool TryFindNumericAffordanceLiteral(string source, out PolicyCompileError error)
        {
            int i = 0;
            int line = 1;
            int col = 1;
            int len = source.Length;

            while (i < len)
            {
                char c = source[i];
                if (c == '#')
                {
                    SkipComment(source, ref i, ref line, ref col);
                    continue;
                }
                if (c == '"' || c == '\'')
                {
                    SkipString(source, ref i, ref line, ref col);
                    continue;
                }

                if (IsIdentStart(c))
                {
                    int identStart = i;
                    while (i < len && IsIdentPart(source[i]))
                    {
                        AdvanceChar(source, ref i, ref line, ref col);
                    }
                    string ident = source.Substring(identStart, i - identStart);
                    SkipWhitespaceAndContinuations(source, ref i, ref line, ref col);
                    if (i < len && source[i] == '(')
                    {
                        AdvanceChar(source, ref i, ref line, ref col); // consume '('
                        if (ScanCallArgsForNumericAffordance(source, ident, ref i, ref line, ref col, out error))
                        {
                            return true;
                        }
                    }
                    continue;
                }

                AdvanceChar(source, ref i, ref line, ref col);
            }

            error = default;
            return false;
        }

        private static bool ScanCallArgsForNumericAffordance(
            string source,
            string callName,
            ref int i,
            ref int line,
            ref int col,
            out PolicyCompileError error)
        {
            int len = source.Length;
            int argIndex = 0;
            bool isInteractObjective = string.Equals(callName, "interact_objective", StringComparison.Ordinal);

            while (i < len)
            {
                SkipWhitespaceAndCommentsAndContinuations(source, ref i, ref line, ref col);
                if (i >= len)
                {
                    break;
                }
                if (source[i] == ')')
                {
                    AdvanceChar(source, ref i, ref line, ref col);
                    break;
                }

                int argStart = i;
                int argLine = line;
                int argCol = col;
                int paren = 0;
                int bracket = 0;
                int eqIndex = -1;

                while (i < len)
                {
                    char c = source[i];
                    if (c == '#')
                    {
                        SkipComment(source, ref i, ref line, ref col);
                        continue;
                    }
                    if (c == '"' || c == '\'')
                    {
                        SkipString(source, ref i, ref line, ref col);
                        continue;
                    }
                    if (paren == 0 && bracket == 0 && (c == ',' || c == ')'))
                    {
                        break;
                    }
                    if (c == '(') paren++;
                    else if (c == ')' && paren > 0) paren--;
                    else if (c == '[') bracket++;
                    else if (c == ']' && bracket > 0) bracket--;
                    else if (paren == 0 && bracket == 0 && eqIndex < 0 && c == '=')
                    {
                        char prev = i > argStart ? source[i - 1] : '\0';
                        char next = i + 1 < len ? source[i + 1] : '\0';
                        if (next != '=' && prev != '!' && prev != '<' && prev != '>')
                        {
                            eqIndex = i;
                        }
                    }

                    AdvanceChar(source, ref i, ref line, ref col);
                }

                int argEnd = i;
                if (eqIndex >= 0)
                {
                    string key = StripCommentsAndContinuations(source.Substring(argStart, eqIndex - argStart)).Trim();
                    if (string.Equals(key, "affordance", StringComparison.Ordinal) ||
                        string.Equals(key, "affordance_name", StringComparison.Ordinal))
                    {
                        string rawVal = StripCommentsAndContinuations(source.Substring(eqIndex + 1, argEnd - (eqIndex + 1))).Trim();
                        if (IsUlongNumericLiteral(rawVal))
                        {
                            error = new PolicyCompileError(
                                $"Raw numeric affordance literal '{rawVal}' is forbidden in Valhalla Policy DSL; use a symbolic affordance name.",
                                "affordance",
                                eqIndex + 1,
                                argLine,
                                argCol);
                            return true;
                        }
                    }
                }
                else if (isInteractObjective && argIndex == 1)
                {
                    string rawVal = StripCommentsAndContinuations(source.Substring(argStart, argEnd - argStart)).Trim();
                    if (IsUlongNumericLiteral(rawVal))
                    {
                        error = new PolicyCompileError(
                            $"Raw numeric affordance literal '{rawVal}' is forbidden in Valhalla Policy DSL; use a symbolic affordance name.",
                            "affordance",
                            argStart,
                            argLine,
                            argCol);
                        return true;
                    }
                }

                argIndex++;
                if (i < len && source[i] == ',')
                {
                    AdvanceChar(source, ref i, ref line, ref col);
                }
                else if (i < len && source[i] == ')')
                {
                    AdvanceChar(source, ref i, ref line, ref col);
                    break;
                }
            }

            error = default;
            return false;
        }

        private static string StripCommentsAndContinuations(string slice)
        {
            if (slice.IndexOf('#') < 0 && slice.IndexOf('\\') < 0)
            {
                return slice;
            }
            var chars = new List<char>(slice.Length);
            bool inStr = false;
            char quote = '\0';
            for (int i = 0; i < slice.Length; i++)
            {
                char c = slice[i];
                if (inStr)
                {
                    chars.Add(c);
                    if (c == '\\' && i + 1 < slice.Length)
                    {
                        chars.Add(slice[++i]);
                        continue;
                    }
                    if (c == quote) inStr = false;
                    continue;
                }
                if (c == '"' || c == '\'')
                {
                    inStr = true;
                    quote = c;
                    chars.Add(c);
                    continue;
                }
                if (c == '#')
                {
                    while (i < slice.Length && slice[i] != '\n') i++;
                    continue;
                }
                if (c == '\\' && i + 1 < slice.Length && (slice[i + 1] == '\r' || slice[i + 1] == '\n'))
                {
                    if (slice[i + 1] == '\r' && i + 2 < slice.Length && slice[i + 2] == '\n') i += 2;
                    else i++;
                    chars.Add(' ');
                    continue;
                }
                chars.Add(c);
            }
            return new string(chars.ToArray());
        }

        private static bool IsUlongNumericLiteral(string raw)
        {
            string t = raw.Trim();
            if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                return ulong.TryParse(t.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _);
            }
            return ulong.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
        }

        private static bool IsIdentStart(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '_';
        private static bool IsIdentPart(char c) => IsIdentStart(c) || (c >= '0' && c <= '9');

        private static void AdvanceChar(string s, ref int i, ref int line, ref int col)
        {
            if (s[i] == '\n')
            {
                line++;
                col = 1;
            }
            else
            {
                col++;
            }
            i++;
        }

        private static void SkipComment(string s, ref int i, ref int line, ref int col)
        {
            while (i < s.Length && s[i] != '\n')
            {
                AdvanceChar(s, ref i, ref line, ref col);
            }
        }

        private static void SkipString(string s, ref int i, ref int line, ref int col)
        {
            char quote = s[i];
            AdvanceChar(s, ref i, ref line, ref col);
            while (i < s.Length)
            {
                char c = s[i];
                if (c == '\\')
                {
                    AdvanceChar(s, ref i, ref line, ref col);
                    if (i < s.Length) AdvanceChar(s, ref i, ref line, ref col);
                    continue;
                }
                AdvanceChar(s, ref i, ref line, ref col);
                if (c == quote) break;
            }
        }

        private static void SkipWhitespaceAndContinuations(string s, ref int i, ref int line, ref int col)
        {
            while (i < s.Length)
            {
                char c = s[i];
                if (c == ' ' || c == '\t' || c == '\r')
                {
                    AdvanceChar(s, ref i, ref line, ref col);
                }
                else if (c == '\\' && i + 1 < s.Length && (s[i + 1] == '\r' || s[i + 1] == '\n'))
                {
                    AdvanceChar(s, ref i, ref line, ref col);
                    if (i < s.Length && s[i] == '\r') AdvanceChar(s, ref i, ref line, ref col);
                    if (i < s.Length && s[i] == '\n') AdvanceChar(s, ref i, ref line, ref col);
                }
                else
                {
                    break;
                }
            }
        }

        private static void SkipWhitespaceAndCommentsAndContinuations(string s, ref int i, ref int line, ref int col)
        {
            while (i < s.Length)
            {
                char c = s[i];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n')
                {
                    AdvanceChar(s, ref i, ref line, ref col);
                }
                else if (c == '#')
                {
                    SkipComment(s, ref i, ref line, ref col);
                }
                else if (c == '\\' && i + 1 < s.Length && (s[i + 1] == '\r' || s[i + 1] == '\n'))
                {
                    AdvanceChar(s, ref i, ref line, ref col);
                    if (i < s.Length && s[i] == '\r') AdvanceChar(s, ref i, ref line, ref col);
                    if (i < s.Length && s[i] == '\n') AdvanceChar(s, ref i, ref line, ref col);
                }
                else
                {
                    break;
                }
            }
        }

        /// <summary>
        /// Compiles Pythonic Policy DSL <paramref name="source"/> or throws <see cref="InvalidOperationException"/>
        /// containing the structured <see cref="PolicyCompileError"/> diagnostic.
        /// </summary>
        public static PolicySubmissionResult CompilePolicyDsl(
            string? source,
            SmartObjectOntology? ontology = null)
        {
            if (!TryCompilePolicyDsl(source, out PolicySubmissionResult? result, out PolicyCompileError error, ontology))
            {
                throw new InvalidOperationException(error.ToString());
            }

            return result!;
        }
    }
}
