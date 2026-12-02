using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace WinMirroring.Secure;

public enum SecureMessage : byte
{
    Hello = 1,
    Auth = 2,
    AuthResult = 3,
    State = 4,
    Frame = 5,
    FrameAck = 6,
    Input = 7,
    SecureAttention = 8,
    Ping = 10,
    ReleaseAll = 11,
    Closing = 12,
}

/// <summary>
/// What is on the device's input desktop. <see cref="Secure"/> is false while the ordinary desktop is in front: then
/// the service shows nothing and presses nothing, whoever asks.
/// </summary>
/// <param name="Kind">"uac", "lock", "logon", "secure" (some other protected desktop) or "desktop".</param>
public sealed record SecureState(bool Secure, string Kind, int Left, int Top, int Width, int Height)
{
    public static SecureState Ordinary { get; } = new(false, "desktop", 0, 0, 0, 0);

    public byte[] Encode() => JsonSerializer.SerializeToUtf8Bytes(this);

    public static SecureState Decode(byte[] payload) =>
        JsonSerializer.Deserialize<SecureState>(payload) ?? throw new InvalidDataException("empty state");
}

/// <summary>
/// Frames inside the TLS tunnel: a 4-byte length, a type byte, a payload. The same frames travel between the service
/// and its agent over their private pipe, so the service relays most of them without looking inside.
/// </summary>
public static class SecureProtocol
{
    public const int DefaultPort = 47622;
    public const int NonceLength = 32;
    public const byte Version = 1;

    /// <summary>Until the other side has proved who it is, it gets to send this much and no more.</summary>
    public const int MaxBeforeAuth = 8 * 1024;
    public const int MaxFromAdmin = 64 * 1024;
    public const int MaxFromDevice = 32 * 1024 * 1024;

    public static readonly TimeSpan AuthTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan PingEvery = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(20);

    /// <summary>
    /// What the administrator's device signs: the server's fresh nonce, the server certificate it sees at its end of
    /// the tunnel, and its own. A signature obtained by someone in the middle names the wrong server certificate.
    /// </summary>
    public static byte[] Challenge(ReadOnlySpan<byte> nonce, string serverFingerprint, string clientFingerprint)
    {
        var text = $"WinMirroring-secure-desktop-v1|{Convert.ToHexString(nonce)}|{serverFingerprint.ToUpperInvariant()}|{clientFingerprint.ToUpperInvariant()}";
        return Encoding.ASCII.GetBytes(text);
    }

    public static byte[] EncodeAuth(byte[] certificate, byte[] signature)
    {
        var payload = new byte[2 + certificate.Length + signature.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(payload, checked((ushort)certificate.Length));
        certificate.CopyTo(payload, 2);
        signature.CopyTo(payload, 2 + certificate.Length);
        return payload;
    }

    public static (byte[] Certificate, byte[] Signature) DecodeAuth(byte[] payload)
    {
        if (payload.Length < 2)
        {
            throw new InvalidDataException("auth too short");
        }

        var length = BinaryPrimitives.ReadUInt16LittleEndian(payload);
        return length == 0 || payload.Length <= 2 + length
            ? throw new InvalidDataException("auth malformed")
            : (payload[2..(2 + length)], payload[(2 + length)..]);
    }

    public static async Task WriteAsync(Stream stream, SecureMessage type, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var buffer = new byte[5 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, payload.Length + 1);
        buffer[4] = (byte)type;
        payload.Span.CopyTo(buffer.AsSpan(5));
        await stream.WriteAsync(buffer, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The next frame, or null when the other side closed the stream between frames.</summary>
    public static async Task<(SecureMessage Type, byte[] Payload)?> ReadAsync(Stream stream, int limit, CancellationToken ct)
    {
        var header = new byte[4];
        if (await stream.ReadAtLeastAsync(header, 4, throwOnEndOfStream: false, ct).ConfigureAwait(false) < 4)
        {
            return null;
        }

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length < 1 || length > limit)
        {
            throw new InvalidDataException($"frame length {length} is out of range");
        }

        var body = new byte[length];
        await stream.ReadExactlyAsync(body, ct).ConfigureAwait(false);
        return ((SecureMessage)body[0], body[1..]);
    }
}

/// <summary>The list of administrator certificates a service lets in, as it is written in the registry or an MSI property.</summary>
public static class AdminList
{
    private static readonly char[] Separators = [';', ',', ' ', '\t', '\r', '\n', '\0'];

    /// <summary>Whole SHA-256 fingerprints (64 hex digits) only; anything else is not a fingerprint and lets nobody in.</summary>
    public static HashSet<string> Parse(IEnumerable<string?> values) =>
        values.SelectMany(v => (v ?? string.Empty).Replace(":", string.Empty, StringComparison.Ordinal).Split(Separators, StringSplitOptions.RemoveEmptyEntries))
            .Where(v => v.Length == 64 && v.All(char.IsAsciiHexDigit))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
}
