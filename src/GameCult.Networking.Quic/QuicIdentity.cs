using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace GameCult.Networking.Quic;

/// <summary>
/// 32-byte peer identifier computed as SHA-256 of the peer's 44-byte RFC 8410 Ed25519 SPKI DER.
/// </summary>
public readonly struct QuicPeerId : IEquatable<QuicPeerId>
{
    /// <summary>Byte length of a <see cref="QuicPeerId"/>.</summary>
    public const int Size = 32;

    private readonly byte[]? _bytes;

    private QuicPeerId(byte[] bytes)
    {
        _bytes = bytes;
    }

    /// <summary>Creates a <see cref="QuicPeerId"/> by copying 32 raw bytes.</summary>
    public static QuicPeerId FromBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != Size)
        {
            throw new ArgumentException($"PeerId must be {Size} bytes.", nameof(bytes));
        }
        return new QuicPeerId(bytes.ToArray());
    }

    /// <summary>Parses a 64-character hexadecimal string into a <see cref="QuicPeerId"/>.</summary>
    public static QuicPeerId Parse(string hex)
    {
        if (!TryParse(hex, out var id))
        {
            throw new FormatException("PeerId must be 64 hexadecimal characters.");
        }
        return id;
    }

    /// <summary>Attempts to parse a 64-character hexadecimal string into a <see cref="QuicPeerId"/>.</summary>
    public static bool TryParse(string? hex, out QuicPeerId peerId)
    {
        peerId = default;
        if (string.IsNullOrWhiteSpace(hex))
        {
            return false;
        }
        var trimmed = hex.Trim();
        if (trimmed.Length != Size * 2)
        {
            return false;
        }
        var bytes = new byte[Size];
        for (int i = 0; i < Size; i++)
        {
            if (!TryHexNibble(trimmed[i * 2], out var hi) || !TryHexNibble(trimmed[i * 2 + 1], out var lo))
            {
                return false;
            }
            bytes[i] = (byte)((hi << 4) | lo);
        }
        peerId = new QuicPeerId(bytes);
        return true;
    }

    private static bool TryHexNibble(char c, out int value)
    {
        if (c >= '0' && c <= '9') { value = c - '0'; return true; }
        if (c >= 'a' && c <= 'f') { value = c - 'a' + 10; return true; }
        if (c >= 'A' && c <= 'F') { value = c - 'A' + 10; return true; }
        value = 0;
        return false;
    }

    /// <summary>Returns whether this struct holds a non-default 32-byte value.</summary>
    public bool IsValid => _bytes != null && _bytes.Length == Size;

    /// <summary>Returns a read-only span over the 32 identifier bytes.</summary>
    public ReadOnlySpan<byte> AsSpan() => _bytes ?? ReadOnlySpan<byte>.Empty;

    /// <summary>Returns a defensive 32-byte copy of the identifier.</summary>
    public byte[] ToArray()
    {
        var copy = new byte[Size];
        if (_bytes != null)
        {
            Buffer.BlockCopy(_bytes, 0, copy, 0, Size);
        }
        return copy;
    }

    /// <summary>Formats the identifier as 64 lowercase hexadecimal characters.</summary>
    public string ToHex()
    {
        if (_bytes == null)
        {
            return new string('0', Size * 2);
        }
        var sb = new StringBuilder(Size * 2);
        for (int i = 0; i < _bytes.Length; i++)
        {
            sb.Append(_bytes[i].ToString("x2"));
        }
        return sb.ToString();
    }

    /// <inheritdoc />
    public bool Equals(QuicPeerId other)
    {
        if (_bytes == null && other._bytes == null) return true;
        if (_bytes == null || other._bytes == null) return false;
        return _bytes.AsSpan().SequenceEqual(other._bytes);
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is QuicPeerId other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        if (_bytes == null || _bytes.Length < 4) return 0;
        return BitConverter.ToInt32(_bytes, 0);
    }

    /// <inheritdoc />
    public override string ToString() => ToHex();

    /// <summary>Equality operator.</summary>
    public static bool operator ==(QuicPeerId left, QuicPeerId right) => left.Equals(right);

    /// <summary>Inequality operator.</summary>
    public static bool operator !=(QuicPeerId left, QuicPeerId right) => !left.Equals(right);
}

/// <summary>
/// Ed25519 Raw Public Key (RFC 7250) identity backed by `cultnet_quic`.
/// Disposing scrubs the private 32-byte seed from managed memory.
/// </summary>
public sealed class QuicRpkIdentity : IDisposable
{
    /// <summary>Byte length of an Ed25519 private seed.</summary>
    public const int SeedSize = 32;

    /// <summary>Byte length of an RFC 8410 Ed25519 SubjectPublicKeyInfo DER encoding.</summary>
    public const int SpkiDerSize = 44;

    private readonly byte[] _seed;
    private readonly byte[] _spkiDer;
    private bool _disposed;

    private QuicRpkIdentity(byte[] seed, QuicPeerId peerId, byte[] spkiDer)
    {
        _seed = seed;
        PeerId = peerId;
        _spkiDer = spkiDer;
    }

    /// <summary>Generates a fresh Ed25519 RPK identity using the native OS CSPRNG.</summary>
    public static unsafe QuicRpkIdentity Generate()
    {
        var seed = new byte[SeedSize];
        fixed (byte* pSeed = seed)
        {
            var rc = NativeMethods.GenerateSeed(pSeed);
            if (rc != NativeMethods.Ok)
            {
                CryptographicOperations.ZeroMemory(seed);
                throw new InvalidOperationException($"cultnet_quic_generate_seed failed with code {rc}.");
            }
        }
        try
        {
            return FromSeed(seed);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    /// <summary>Derives an Ed25519 RPK identity deterministically from a 32-byte seed.</summary>
    public static unsafe QuicRpkIdentity FromSeed(ReadOnlySpan<byte> seed)
    {
        if (seed.Length != SeedSize)
        {
            throw new ArgumentException($"Ed25519 seed must be {SeedSize} bytes.", nameof(seed));
        }
        var seedCopy = seed.ToArray();
        var peerBytes = new byte[QuicPeerId.Size];
        var spki = new byte[SpkiDerSize];
        fixed (byte* pSeed = seedCopy)
        fixed (byte* pPeer = peerBytes)
        fixed (byte* pSpki = spki)
        {
            var rc = NativeMethods.PeerIdFromSeed(pSeed, pPeer, pSpki);
            if (rc != NativeMethods.Ok)
            {
                CryptographicOperations.ZeroMemory(seedCopy);
                throw new InvalidOperationException($"cultnet_quic_peer_id_from_seed failed with code {rc}.");
            }
        }
        return new QuicRpkIdentity(seedCopy, QuicPeerId.FromBytes(peerBytes), spki);
    }

    /// <summary>Verified <see cref="QuicPeerId"/> derived from this identity's SPKI DER.</summary>
    public QuicPeerId PeerId { get; }

    /// <summary>44-byte RFC 8410 Ed25519 SubjectPublicKeyInfo DER encoding.</summary>
    public ReadOnlyMemory<byte> SpkiDer => _spkiDer;

    internal byte[] GetSeedUnsafe()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(QuicRpkIdentity));
        }
        return _seed;
    }

    /// <summary>Scrubs the private 32-byte Ed25519 seed from memory.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CryptographicOperations.ZeroMemory(_seed);
    }
}

/// <summary>
/// RPK verification mode passed to native `cultnet_quic_endpoint_open`.
/// </summary>
public enum QuicTrustMode
{
    /// <summary>Fail-closed allowlist (only explicitly allowed PeerIds succeed).</summary>
    AllowList = 0,
    /// <summary>Explicit opt-in: accept any valid Ed25519 RFC 7250 RPK peer.</summary>
    AllowAnyRpk = 1,
}

/// <summary>
/// Explicit RPK trust policy for <see cref="QuicEndpoint"/>. Defaults to fail-closed empty allowlist.
/// </summary>
public sealed class QuicTrustPolicy
{
    /// <summary>Trust mode.</summary>
    public QuicTrustMode Mode { get; }

    /// <summary>Initial allowlisted peer identifiers.</summary>
    public IReadOnlyList<QuicPeerId> AllowedPeers { get; }

    private QuicTrustPolicy(QuicTrustMode mode, IReadOnlyList<QuicPeerId> allowedPeers)
    {
        Mode = mode;
        AllowedPeers = allowedPeers;
    }

    /// <summary>Fail-closed default policy (empty allowlist).</summary>
    public static QuicTrustPolicy Default => new QuicTrustPolicy(QuicTrustMode.AllowList, Array.Empty<QuicPeerId>());

    /// <summary>Pins a single expected remote <see cref="QuicPeerId"/>.</summary>
    public static QuicTrustPolicy Pinned(QuicPeerId peerId)
    {
        if (!peerId.IsValid) throw new ArgumentException("PeerId must be valid.", nameof(peerId));
        return new QuicTrustPolicy(QuicTrustMode.AllowList, new[] { peerId });
    }

    /// <summary>Initializes an allowlist of trusted <see cref="QuicPeerId"/> values.</summary>
    public static QuicTrustPolicy AllowList(IEnumerable<QuicPeerId> peers)
    {
        if (peers == null) throw new ArgumentNullException(nameof(peers));
        var list = peers.Distinct().ToArray();
        foreach (var p in list)
        {
            if (!p.IsValid) throw new ArgumentException("AllowList contains an invalid PeerId.", nameof(peers));
        }
        return new QuicTrustPolicy(QuicTrustMode.AllowList, list);
    }

    /// <summary>Explicit opt-in allowing any valid Ed25519 RFC 7250 Raw Public Key.</summary>
    public static QuicTrustPolicy AllowAnyRpkInsecureOptIn() =>
        new QuicTrustPolicy(QuicTrustMode.AllowAnyRpk, Array.Empty<QuicPeerId>());
}
