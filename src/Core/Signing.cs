using System.Security.Cryptography;
using System.Text;

namespace Falk.Core;

public static class Hashes
{
    public static bool IsSha256(string? s) => s is { Length: 64 } && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    public static string Of(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));

    /// <summary>Reading and hashing gigabytes on every core freezes the PC, so only a few files are hashed at once.</summary>
    internal static readonly SemaphoreSlim Gate = new(Math.Clamp(Environment.ProcessorCount / 4, 1, 4));

    public static async Task<string> OfFileAsync(string path, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);
        try { return await ReadAsync(path, ct); }
        finally { Gate.Release(); }
    }

    static async Task<string> ReadAsync(string path, CancellationToken ct)
    {
        await using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 17,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(s, ct));
    }
}

/// <summary>Detached signature file: {file}.sig</summary>
public sealed record Signature(string KeyId, string Value);

/// <summary>Payload and signature in one file, so a client can never fetch a mismatched pair.</summary>
public sealed record Envelope(string Payload, Signature Signature);

/// <summary>ECDSA P-256 / SHA-256. The purpose is part of what is signed: a manifest cannot pose as latest.json.</summary>
public static class Signing
{
    public const string ManifestPurpose = "falk-manifest-v1";
    public const string LatestPurpose = "falk-latest-v1";

    internal static byte[] Message(string purpose, ReadOnlySpan<byte> data) => [.. Encoding.ASCII.GetBytes(purpose), 0, .. data];

    public static string KeyId(ECDsa key) => Hashes.Of(key.ExportSubjectPublicKeyInfo())[..16];

    public static Signature Sign(ECDsa key, string purpose, ReadOnlySpan<byte> data) =>
        new(KeyId(key), Convert.ToBase64String(key.SignData(Message(purpose, data), HashAlgorithmName.SHA256)));

    public static byte[] Seal(ECDsa key, string purpose, byte[] payload) =>
        Json.Write(new Envelope(Convert.ToBase64String(payload), Sign(key, purpose, payload)));
}

/// <summary>Public keys the launcher trusts. More than one allows changing the key without breaking old installs.</summary>
public sealed class TrustedKeys
{
    readonly Dictionary<string, byte[]> keys = [];

    public TrustedKeys(IEnumerable<string> base64Spki)
    {
        foreach (string k in base64Spki)
        {
            byte[] spki = Convert.FromBase64String(k.Trim());
            keys[Hashes.Of(spki)[..16]] = spki;
        }
    }

    public int Count => keys.Count;

    public void Verify(string purpose, ReadOnlySpan<byte> data, Signature sig)
    {
        if (!keys.TryGetValue(sig.KeyId, out var spki)) throw new SecurityException("Подпись сделана неизвестным ключом");
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(spki, out _);
        byte[] value;
        try { value = Convert.FromBase64String(sig.Value); }
        catch (FormatException) { throw new SecurityException("Подпись повреждена"); }
        if (!key.VerifyData(Signing.Message(purpose, data), value, HashAlgorithmName.SHA256))
            throw new SecurityException("Подпись не совпадает: файл изменён");
    }

    public byte[] Open(string purpose, ReadOnlySpan<byte> envelope)
    {
        var e = Json.Read<Envelope>(envelope);
        byte[] payload;
        try { payload = Convert.FromBase64String(e.Payload); }
        catch (FormatException) { throw new SecurityException("Подписанный файл повреждён"); }
        Verify(purpose, payload, e.Signature);
        return payload;
    }
}

public sealed class SecurityException(string message) : Exception(message);
