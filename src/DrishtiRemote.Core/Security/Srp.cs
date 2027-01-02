using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace DrishtiRemote.Core.Security;

/// <summary>A stored SRP verifier (salt + v = g^x mod N + KDF metadata). No plaintext password is retained.</summary>
public sealed record SrpVerifier(byte[] Salt, byte[] Verifier, string Kdf = Srp.KdfSha256V1, int KdfIterations = 0);

/// <summary>
/// SRP-6a over the RFC 3526 2048-bit MODP group (group 14) with SHA-256.
/// The protocol is symmetric for direct and relayed connections, so the relay server
/// only ever sees opaque SRP messages and can neither impersonate the host nor
/// perform an offline dictionary attack on the one-time code / password.
/// </summary>
public static class Srp
{
    public const string DefaultIdentity = "drishti";
    public const int SaltSize = 16;
    public const int KeySize = 32;
    public const int PublicKeySize = 256;
    public const string KdfSha256V1 = "sha256-v1";
    public const string KdfPbkdf2Sha256V1 = "pbkdf2-sha256-v1";
    public const int DefaultPbkdf2Iterations = 210_000;
    public const int MinPbkdf2Iterations = 10_000;
    public const int MaxPbkdf2Iterations = 1_000_000;

    public static readonly string[] SupportedKdfs = [KdfPbkdf2Sha256V1, KdfSha256V1];

    // RFC 3526, 2048-bit MODP Group (group 14).
    private const string PrimeHex =
        "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD1" +
        "29024E088A67CC74020BBEA63B139B22514A08798E3404DD" +
        "EF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245" +
        "E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7ED" +
        "EE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3D" +
        "C2007CB8A163BF0598DA48361C55D39A69163FA8FD24CF5F" +
        "83655D23DCA3AD961C62F356208552BB9ED529077096966D" +
        "670C354E4ABC9804F1746C08CA18217C32905E462E36CE3B" +
        "E39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9" +
        "DE2BCBF6955817183995497CEA956AE515D2261898FA0510" +
        "15728E5A8AACAA68FFFFFFFFFFFFFFFF";

    public static readonly BigInteger N;
    public static readonly BigInteger G = new(2);

    private static readonly byte[] NBytes;
    private static readonly byte[] GBytes;
    private static readonly byte[] NPadded;
    private static readonly byte[] GPadded;
    private static readonly byte[] KMultiplierBytes;
    private static readonly byte[] GeneratorHashXor;
    private static readonly byte[] IdentityHash;

    static Srp()
    {
        NBytes = Convert.FromHexString(PrimeHex);
        N = new BigInteger(NBytes, isUnsigned: true, isBigEndian: true);
        GBytes = [2];
        NPadded = Pad(N);
        GPadded = Pad(G);

        // k = H(N | PAD(g))  (RFC 5054 style, with SHA-256)
        KMultiplierBytes = HashParts(NBytes, GPadded);

        // H(N) XOR H(g) for the client evidence M1
        var hn = SHA256.HashData(NBytes);
        var hg = SHA256.HashData(GBytes);
        GeneratorHashXor = new byte[hn.Length];
        for (var i = 0; i < hn.Length; i++)
        {
            GeneratorHashXor[i] = (byte)(hn[i] ^ hg[i]);
        }

        IdentityHash = SHA256.HashData(Encoding.UTF8.GetBytes(DefaultIdentity));
    }

    /// <summary>k = H(N | PAD(g)) as an integer.</summary>
    public static BigInteger KMultiplier => new(KMultiplierBytes, isUnsigned: true, isBigEndian: true);

    /// <summary>Creates a verifier for a secret. For unattended access, prefer <see cref="KdfPbkdf2Sha256V1"/> and persist salt + verifier + KDF metadata.</summary>
    public static SrpVerifier CreateVerifier(string identity, string secret, byte[]? salt = null, string kdf = KdfSha256V1, int kdfIterations = 0)
    {
        ArgumentException.ThrowIfNullOrEmpty(identity);
        ArgumentException.ThrowIfNullOrEmpty(secret);
        var normalizedKdf = NormalizeKdf(kdf);
        var iterations = ResolveKdfIterations(normalizedKdf, kdfIterations);
        salt ??= RandomNumberGenerator.GetBytes(SaltSize);
        if (salt.Length < 8)
        {
            throw new ArgumentException("Salt must be at least 8 bytes.", nameof(salt));
        }

        var x = ComputeX(identity, secret, salt, normalizedKdf, iterations);
        var v = BigInteger.ModPow(G, x, N);
        return new SrpVerifier(salt.ToArray(), Pad(v), normalizedKdf, iterations);
    }

    /// <summary>
    /// Checks a candidate secret against a stored verifier without keeping SRP state.
    /// Used by the host settings UI to confirm the current unattended password.
    /// </summary>
    public static bool VerifySecret(SrpVerifier verifier, string identity, string secret)
    {
        ArgumentNullException.ThrowIfNull(verifier);
        ArgumentException.ThrowIfNullOrEmpty(identity);
        if (string.IsNullOrEmpty(secret) || verifier.Salt.Length < 8 || verifier.Verifier.Length != PublicKeySize)
        {
            return false;
        }

        SrpVerifier candidate;
        try
        {
            candidate = CreateVerifier(identity, secret, verifier.Salt, verifier.Kdf, verifier.KdfIterations);
        }
        catch (ArgumentException)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(candidate.Verifier, verifier.Verifier);
    }

    internal static string NormalizeKdf(string? kdf) => kdf switch
    {
        null or "" or KdfSha256V1 => KdfSha256V1,
        KdfPbkdf2Sha256V1 => KdfPbkdf2Sha256V1,
        _ => throw new ArgumentException("Unsupported SRP KDF.", nameof(kdf)),
    };

    internal static int ResolveKdfIterations(string kdf, int iterations) => kdf switch
    {
        KdfSha256V1 => 0,
        KdfPbkdf2Sha256V1 => ResolvePbkdf2Iterations(iterations),
        _ => throw new ArgumentException("Unsupported SRP KDF.", nameof(kdf)),
    };

    private static int ResolvePbkdf2Iterations(int iterations)
    {
        var resolved = iterations == 0 ? DefaultPbkdf2Iterations : iterations;
        if (resolved is < MinPbkdf2Iterations or > MaxPbkdf2Iterations)
        {
            throw new ArgumentException("Invalid SRP KDF iteration count.", nameof(iterations));
        }

        return resolved;
    }

    /// <summary>Derives AES-256 keys for each direction from the SRP session key material.</summary>
    public static (byte[] ControllerToHostKey, byte[] HostToControllerKey) DeriveSessionKeys(byte[] srpKey)
    {
        ArgumentNullException.ThrowIfNull(srpKey);
        var c2h = HKDF.DeriveKey(HashAlgorithmName.SHA256, srpKey, 32, salt: null, info: Encoding.UTF8.GetBytes("drishti/c2h/v1"));
        var h2c = HKDF.DeriveKey(HashAlgorithmName.SHA256, srpKey, 32, salt: null, info: Encoding.UTF8.GetBytes("drishti/h2c/v1"));
        return (c2h, h2c);
    }

    /// <summary>Derives a post-SRP 64-bit UDP P2P session token bound to the SRP session key and initial relay token.</summary>
    public static ulong DeriveP2PToken(byte[] srpKey, ulong previousToken)
    {
        ArgumentNullException.ThrowIfNull(srpKey);
        var prefix = "drishti/p2p-token/v1"u8;
        var info = new byte[prefix.Length + 8];
        prefix.CopyTo(info);
        BinaryPrimitives.WriteUInt64BigEndian(info.AsSpan(prefix.Length, 8), previousToken);
        var derived = HKDF.DeriveKey(HashAlgorithmName.SHA256, srpKey, 8, salt: null, info: info);
        return BinaryPrimitives.ReadUInt64BigEndian(derived);
    }

    internal static BigInteger ComputeX(string identity, string secret, byte[] salt, string kdf = KdfSha256V1, int kdfIterations = 0)
    {
        var inner = HashParts(Encoding.UTF8.GetBytes(identity), [0x3A], Encoding.UTF8.GetBytes(secret));
        var normalizedKdf = NormalizeKdf(kdf);
        byte[] outer;
        if (normalizedKdf == KdfSha256V1)
        {
            outer = HashParts(salt, inner);
        }
        else
        {
            var iterations = ResolveKdfIterations(normalizedKdf, kdfIterations);
            var hexBytes = Encoding.ASCII.GetBytes(Convert.ToHexString(inner).ToLowerInvariant());
            try
            {
                outer = Rfc2898DeriveBytes.Pbkdf2(hexBytes, salt, iterations, HashAlgorithmName.SHA256, KeySize);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(hexBytes);
            }
        }

        return new BigInteger(outer, isUnsigned: true, isBigEndian: true);
    }

    internal static byte[] Pad(BigInteger value, int length = PublicKeySize)
    {
        var raw = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (raw.Length == 1 && raw[0] == 0)
        {
            return new byte[length];
        }

        if (raw.Length > length)
        {
            return raw[^length..];
        }

        var result = new byte[length];
        raw.CopyTo(result.AsSpan(length - raw.Length));
        return result;
    }

    internal static BigInteger FromPublicBytes(byte[] value) => new(value, isUnsigned: true, isBigEndian: true);

    internal static BigInteger RandomScalar()
    {
        Span<byte> bytes = stackalloc byte[32];
        while (true)
        {
            RandomNumberGenerator.Fill(bytes);
            var value = new BigInteger(bytes, isUnsigned: true, isBigEndian: true);
            if (value > BigInteger.One)
            {
                return value;
            }
        }
    }

    internal static byte[] ComputeClientEvidence(byte[] salt, byte[] aBytes, byte[] bBytes, byte[] sessionKeyHash)
    {
        return HashParts(GeneratorHashXor, IdentityHash, salt, aBytes, bBytes, sessionKeyHash);
    }

    internal static byte[] ComputeHostEvidence(byte[] aBytes, byte[] clientEvidence, byte[] sessionKeyHash)
    {
        return HashParts(aBytes, clientEvidence, sessionKeyHash);
    }

    internal static byte[] HashParts(params byte[][] parts)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var part in parts)
        {
            hash.AppendData(part);
        }

        return hash.GetHashAndReset();
    }

    public static string FormatPublicKey(BigInteger value) => Convert.ToHexString(Pad(value));
}

/// <summary>Controller-side SRP state. One instance per connection attempt.</summary>
public sealed class SrpClientSession
{
    private readonly BigInteger _a;
    private readonly BigInteger _aPublic;
    private readonly string _identity;
    private readonly string _secret;

    private byte[]? _expectedHostEvidence;
    private byte[]? _sessionKey;

    public SrpClientSession(string identity, string secret)
    {
        ArgumentException.ThrowIfNullOrEmpty(identity);
        ArgumentException.ThrowIfNullOrEmpty(secret);
        _identity = identity;
        _secret = secret;
        _a = Srp.RandomScalar();
        _aPublic = BigInteger.ModPow(Srp.G, _a, Srp.N);
    }

    /// <summary>A = g^a mod N, padded to 256 bytes.</summary>
    public byte[] A => Srp.Pad(_aPublic);

    /// <summary>Computes M1 and the expected host proof M2 from the host's salt, public key B, and optional KDF params.</summary>
    public byte[] ComputeProof(byte[] salt, byte[] bBytes, string kdf = Srp.KdfSha256V1, int kdfIterations = 0)
    {
        if (_sessionKey is not null)
        {
            throw new InvalidOperationException("SRP proof was already computed for this session.");
        }

        if (salt is null || salt.Length < 8)
        {
            throw new ArgumentException("Invalid SRP salt.", nameof(salt));
        }

        if (bBytes is null || bBytes.Length == 0 || bBytes.Length > Srp.PublicKeySize + 8)
        {
            throw new ArgumentException("Invalid SRP host public key.", nameof(bBytes));
        }

        var b = Srp.FromPublicBytes(bBytes);
        var bMod = b % Srp.N;
        if (bMod.IsZero || bMod.IsOne || bMod == Srp.N - BigInteger.One)
        {
            throw new InvalidOperationException("Invalid SRP host public key value.");
        }

        var x = Srp.ComputeX(_identity, _secret, salt, kdf, kdfIterations);
        var v = BigInteger.ModPow(Srp.G, x, Srp.N);
        var u = Srp.FromPublicBytes(Srp.HashParts(Srp.Pad(_aPublic), Srp.Pad(bMod)));

        var diff = (bMod - Srp.KMultiplier * v) % Srp.N;
        if (diff.Sign < 0)
        {
            diff += Srp.N;
        }

        if (diff.IsZero)
        {
            throw new InvalidOperationException("Invalid SRP session.");
        }

        // S = (B - k*g^x)^(a + u*x) mod N
        var exponent = _a + u * x;
        var s = BigInteger.ModPow(diff, exponent, Srp.N);
        var kHash = SHA256.HashData(Srp.Pad(s));

        var aBytes = Srp.Pad(_aPublic);
        var bPadded = Srp.Pad(bMod);
        var m1 = Srp.ComputeClientEvidence(salt, aBytes, bPadded, kHash);

        _expectedHostEvidence = Srp.ComputeHostEvidence(aBytes, m1, kHash);
        _sessionKey = kHash;
        return m1;
    }

    /// <summary>Verifies the host's M2 proof in constant time.</summary>
    public bool VerifyHostProof(byte[] hostEvidence)
    {
        return _expectedHostEvidence is not null
               && hostEvidence is not null
               && CryptographicOperations.FixedTimeEquals(_expectedHostEvidence, hostEvidence);
    }

    public byte[] SessionKey => _sessionKey?.ToArray()
        ?? throw new InvalidOperationException("SRP proof has not been computed yet.");
}

/// <summary>Host-side SRP state. One instance per connection attempt.</summary>
public sealed class SrpHostSession
{
    private readonly BigInteger _b;
    private readonly BigInteger _bPublic;
    private readonly SrpVerifier _verifier;
    private readonly BigInteger _v;

    private byte[]? _hostEvidence;
    private byte[]? _sessionKey;

    public SrpHostSession(SrpVerifier verifier)
    {
        ArgumentNullException.ThrowIfNull(verifier);
        if (verifier.Salt.Length < 8 || verifier.Verifier.Length != Srp.PublicKeySize)
        {
            throw new ArgumentException("Invalid SRP verifier.", nameof(verifier));
        }

        _verifier = verifier;
        _v = Srp.FromPublicBytes(verifier.Verifier);
        if (_v.IsZero || _v.IsOne || _v >= Srp.N - BigInteger.One)
        {
            throw new ArgumentException("Invalid SRP verifier value.", nameof(verifier));
        }

        _b = Srp.RandomScalar();
        _bPublic = (Srp.KMultiplier * _v + BigInteger.ModPow(Srp.G, _b, Srp.N)) % Srp.N;
        if (_bPublic.IsZero || _bPublic.IsOne)
        {
            throw new InvalidOperationException("Failed to generate SRP host challenge.");
        }
    }

    public byte[] Salt => _verifier.Salt.ToArray();

    /// <summary>B = (k*v + g^b) mod N, padded to 256 bytes.</summary>
    public byte[] B => Srp.Pad(_bPublic);

    /// <summary>Verifies the controller's evidence M1 and produces the host evidence M2.</summary>
    public bool VerifyClientProof(byte[] aBytes, byte[] clientEvidence)
    {
        if (aBytes is null || aBytes.Length == 0 || aBytes.Length > Srp.PublicKeySize + 8 || clientEvidence is null || clientEvidence.Length != 32)
        {
            return false;
        }

        var a = Srp.FromPublicBytes(aBytes) % Srp.N;
        if (a.IsZero || a.IsOne || a == Srp.N - BigInteger.One)
        {
            return false;
        }

        var aPadded = Srp.Pad(a);
        var bPadded = Srp.Pad(_bPublic);
        var u = Srp.FromPublicBytes(Srp.HashParts(aPadded, bPadded));

        // S = (A * v^u)^b mod N
        var vu = BigInteger.ModPow(_v, u, Srp.N);
        var sBase = a * vu % Srp.N;
        var s = BigInteger.ModPow(sBase, _b, Srp.N);
        var kHash = SHA256.HashData(Srp.Pad(s));

        var expectedM1 = Srp.ComputeClientEvidence(_verifier.Salt, aPadded, bPadded, kHash);
        if (!CryptographicOperations.FixedTimeEquals(expectedM1, clientEvidence))
        {
            return false;
        }

        _hostEvidence = Srp.ComputeHostEvidence(aPadded, expectedM1, kHash);
        _sessionKey = kHash;
        return true;
    }

    public byte[] HostEvidence => _hostEvidence?.ToArray()
        ?? throw new InvalidOperationException("Client proof has not been verified yet.");

    public byte[] SessionKey => _sessionKey?.ToArray()
        ?? throw new InvalidOperationException("Client proof has not been verified yet.");
}
