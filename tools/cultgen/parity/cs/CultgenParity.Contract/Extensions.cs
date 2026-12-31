#nullable enable
using System;
using System.Runtime.CompilerServices;
using System.Threading;

[assembly: InternalsVisibleTo("CultgenParity.Tests")]

namespace CultgenParity.Contract
{
    public sealed class ParityDomainException : ArgumentException
    {
        public ParityDomainException(string domain, string message)
            : base($"{domain}: {message}")
        {
            Domain = domain;
        }

        public string Domain { get; }
    }

    internal static class ParityKeys
    {
        public static string ResultKey(string invocationId, int seq) => $"{invocationId}:{seq}";
    }

    public sealed partial class ValidatedPayload
    {
        private static readonly AsyncLocal<int> CallCount = new();

        internal static int ValidateCallCount
        {
            get => CallCount.Value;
            set => CallCount.Value = value;
        }

        partial void Validate()
        {
            CallCount.Value++;
            if (string.Equals(Label, "forbidden", StringComparison.Ordinal))
            {
                throw new ParityDomainException("ValidatedPayload", "label must not be 'forbidden'");
            }

            if (Raw.IsEmpty)
            {
                throw new ParityDomainException("ValidatedPayload", "raw bytes must not be empty");
            }
        }
    }

    public sealed partial class ValidatedDoc
    {
        private static readonly AsyncLocal<int> CallCount = new();

        internal static int ValidateCallCount
        {
            get => CallCount.Value;
            set => CallCount.Value = value;
        }

        partial void Validate()
        {
            CallCount.Value++;
            if (string.Equals(Title, "forbidden", StringComparison.Ordinal))
            {
                throw new ParityDomainException("ValidatedDoc", "title must not be 'forbidden'");
            }

            if (Payload.IsEmpty)
            {
                throw new ParityDomainException("ValidatedDoc", "payload bytes must not be empty");
            }
        }
    }

    public sealed partial class ValidatedResult
    {
        private static readonly AsyncLocal<int> CallCount = new();

        internal static int ValidateCallCount
        {
            get => CallCount.Value;
            set => CallCount.Value = value;
        }

        partial void Validate()
        {
            CallCount.Value++;
            if (string.Equals(InvocationId, "forbidden", StringComparison.Ordinal))
            {
                throw new ParityDomainException("ValidatedResult", "invocation_id must not be 'forbidden'");
            }
        }
    }
}
