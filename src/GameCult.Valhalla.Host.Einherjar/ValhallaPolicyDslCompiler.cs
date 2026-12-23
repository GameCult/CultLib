using System;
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

            string sourceSha256 = BotEntryMeta.ComputePolicyDslHash(source!);
            string ontologyDigest = ontology == null ? string.Empty : ontology.ComputeCanonicalDigest();
            result = new PolicySubmissionResult(compiled, sourceSha256, ontologyDigest);
            return true;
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
