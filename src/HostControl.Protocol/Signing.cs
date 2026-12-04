using System.Security.Cryptography;
using System.Text;

namespace HostControl.Protocol;

/// <summary>
/// Request and response signatures between hub and agent (ECDSA P-256, SHA-256, IEEE P1363 format).
/// The hub signs every request with its private key; the agent only knows the hub's public keys.
/// The agent signs every response with its own key; the hub pins that public key at enrollment.
/// TLS may be terminated by a proxy (e.g. Cloudflare), so authenticity does not depend on it.
/// </summary>
public static class Signing
{
    public const string HeaderKeyId = "X-HC-Key";
    public const string HeaderTimestamp = "X-HC-Timestamp";
    public const string HeaderNonce = "X-HC-Nonce";
    public const string HeaderSignature = "X-HC-Signature";

    /// <summary>Maximum clock difference accepted for a signed request or response.</summary>
    public static readonly TimeSpan MaxSkew = TimeSpan.FromSeconds(60);

    public static string CanonicalRequest(string method, string pathAndQuery, long timestamp, string nonce, string audience, ReadOnlySpan<byte> body) =>
        string.Join('\n', "HC1-REQ", method.ToUpperInvariant(), pathAndQuery, timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture),
            nonce, audience, BodyHash(body));

    public static string CanonicalResponse(int status, string requestNonce, long timestamp, string audience, ReadOnlySpan<byte> body) =>
        string.Join('\n', "HC1-RES", status.ToString(System.Globalization.CultureInfo.InvariantCulture), requestNonce,
            timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture), audience, BodyHash(body));

    public static string BodyHash(ReadOnlySpan<byte> body) => Convert.ToBase64String(SHA256.HashData(body));

    public static string Sign(ECDsa key, string canonical) =>
        Convert.ToBase64String(key.SignData(Encoding.UTF8.GetBytes(canonical), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

    public static bool Verify(ECDsa publicKey, string canonical, string signature)
    {
        Span<byte> sig = stackalloc byte[128];
        if (!Convert.TryFromBase64String(signature, sig, out var len)) return false;
        return publicKey.VerifyData(Encoding.UTF8.GetBytes(canonical), sig[..len], HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    public static string NewNonce() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    public static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    // Compared as a range: "now - timestamp" overflows for extreme values a client can send.
    public static bool IsFresh(long timestamp)
    {
        var now = Now();
        var skew = (long)MaxSkew.TotalSeconds;
        return timestamp >= now - skew && timestamp <= now + skew;
    }

    public static ECDsa CreateKey() => ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public static string ExportPrivatePem(ECDsa key) => key.ExportPkcs8PrivateKeyPem();

    public static string ExportPublicPem(ECDsa key) => key.ExportSubjectPublicKeyInfoPem();

    public static ECDsa ImportPem(string pem)
    {
        var key = ECDsa.Create();
        key.ImportFromPem(pem);
        return key;
    }

    /// <summary>Short, stable identifier of a public key (first 16 chars of base64url SHA-256 over the SPKI).</summary>
    public static string KeyId(ECDsa key)
    {
        var hash = SHA256.HashData(key.ExportSubjectPublicKeyInfo());
        return Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_')[..16];
    }

    public static string KeyId(string publicPem)
    {
        using var key = ImportPem(publicPem);
        return KeyId(key);
    }
}
