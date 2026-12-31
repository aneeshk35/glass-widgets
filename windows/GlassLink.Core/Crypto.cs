using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace GlassLink;

/// <summary>Encrypts the private key at rest. Windows uses DPAPI; tests use a no-op.</summary>
public interface IKeyProtector
{
    byte[] Protect(byte[] data);
    byte[] Unprotect(byte[] data);
}

public sealed class PlainKeyProtector : IKeyProtector
{
    public byte[] Protect(byte[] data) => data;
    public byte[] Unprotect(byte[] data) => data;
}

/// <summary>This device's long-lived identity. The private key never leaves the machine.</summary>
public sealed class DeviceIdentity
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required ECDiffieHellman Key { get; init; }
    public byte[] PublicKeyX963 => LinkCrypto.ExportX963(Key);
    public string PublicKeyBase64 => Convert.ToBase64String(PublicKeyX963);

    public static DeviceIdentity LoadOrCreate(string dataDir, string name, IKeyProtector protector)
    {
        Directory.CreateDirectory(dataDir);
        var idPath = Path.Combine(dataDir, "device-id.txt");
        var keyPath = Path.Combine(dataDir, "identity.key");

        string id;
        if (File.Exists(idPath)) id = File.ReadAllText(idPath).Trim();
        else
        {
            id = Guid.NewGuid().ToString().ToLowerInvariant();
            File.WriteAllText(idPath, id);
        }

        var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        if (File.Exists(keyPath))
        {
            try { key.ImportECPrivateKey(protector.Unprotect(File.ReadAllBytes(keyPath)), out _); }
            catch { key = CreateAndSave(keyPath, protector); }
        }
        else key = CreateAndSave(keyPath, protector);

        return new DeviceIdentity { Id = id, Name = name, Key = key };
    }

    private static ECDiffieHellman CreateAndSave(string path, IKeyProtector protector)
    {
        var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        File.WriteAllBytes(path, protector.Protect(key.ExportECPrivateKey()));
        return key;
    }
}

public static class LinkCrypto
{
    private static readonly byte[] SessionInfo = Encoding.UTF8.GetBytes("glass-widgets/2 session");

    /// <summary>Uncompressed X9.63 encoding (0x04 || X || Y), the same bytes CryptoKit uses.</summary>
    public static byte[] ExportX963(ECDiffieHellman key)
    {
        var p = key.ExportParameters(false);
        var result = new byte[65];
        result[0] = 0x04;
        p.Q.X!.CopyTo(result, 1);
        p.Q.Y!.CopyTo(result, 33);
        return result;
    }

    public static ECDiffieHellman? ImportX963(string base64)
    {
        try
        {
            var data = Convert.FromBase64String(base64);
            if (data.Length != 65 || data[0] != 0x04) return null;
            var parameters = new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = data[1..33], Y = data[33..65] },
            };
            var key = ECDiffieHellman.Create(parameters);
            return key;
        }
        catch
        {
            return null;
        }
    }

    public static byte[] Transcript(byte[] initiatorHello, byte[] responderHello)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        h.AppendData(Encoding.UTF8.GetBytes("GW2"));
        h.AppendData(initiatorHello);
        h.AppendData(responderHello);
        return h.GetHashAndReset();
    }

    /// <summary>Returns (initiator→responder key, responder→initiator key).</summary>
    public static (byte[] I2R, byte[] R2I) SessionKeys(
        ECDiffieHellman ephemeral, ECDiffieHellman identity, ECDiffieHellman peerEphemeral, ECDiffieHellman peerIdentity, byte[] transcript)
    {
        var s1 = ephemeral.DeriveRawSecretAgreement(peerEphemeral.PublicKey);
        var s2 = identity.DeriveRawSecretAgreement(peerIdentity.PublicKey);
        var okm = HKDF.DeriveKey(HashAlgorithmName.SHA256, [.. s1, .. s2], 64, transcript, SessionInfo);
        return (okm[..32], okm[32..]);
    }

    public static string PairingCode(byte[] transcript)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        h.AppendData(Encoding.UTF8.GetBytes("GW2-pair"));
        h.AppendData(transcript);
        var d = h.GetHashAndReset();
        var n = BinaryPrimitives.ReadUInt32BigEndian(d) % 1_000_000;
        return n.ToString("D6");
    }

    public static string HexSha256(IncrementalHash h) => Convert.ToHexStringLower(h.GetHashAndReset());
}

/// <summary>AES-256-GCM with a per-direction frame counter as the nonce.</summary>
public sealed class FrameCipher(byte[] sendKey, byte[] receiveKey) : IDisposable
{
    private readonly AesGcm _send = new(sendKey, 16);
    private readonly AesGcm _receive = new(receiveKey, 16);
    private ulong _sendCounter;
    private ulong _receiveCounter;

    private static byte[] Nonce(ulong counter)
    {
        var n = new byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(n.AsSpan(4), counter);
        return n;
    }

    public byte[] Seal(ReadOnlySpan<byte> plaintext)
    {
        var output = new byte[plaintext.Length + 16];
        _send.Encrypt(Nonce(_sendCounter), plaintext, output.AsSpan(0, plaintext.Length), output.AsSpan(plaintext.Length));
        _sendCounter++;
        return output;
    }

    public byte[] Open(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 16) throw new CryptographicException("frame too short");
        var plain = new byte[frame.Length - 16];
        _receive.Decrypt(Nonce(_receiveCounter), frame[..^16], frame[^16..], plain);
        _receiveCounter++;
        return plain;
    }

    public void Dispose()
    {
        _send.Dispose();
        _receive.Dispose();
    }
}

internal static class Json
{
    // Messages keep non-ASCII as UTF-8 (PROTOCOL.md) so the 4 MiB text limit maps onto the frame limit.
    // The default encoder writes every non-ASCII char as a 6-byte \uXXXX escape.
    private static readonly JsonSerializerOptions MessageOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static byte[] Bytes(object value) => JsonSerializer.SerializeToUtf8Bytes(value, MessageOptions);
    /// <summary>Plaintext handshake frames. Their exact bytes are hashed, so any encoding works; this one stays as v1 wrote it.</summary>
    public static byte[] HandshakeBytes(object value) => JsonSerializer.SerializeToUtf8Bytes(value);
    public static string? Str(this JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    public static double? Num(this JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
    public static bool? Bool(this JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) ? v.GetBoolean() : null;
}
