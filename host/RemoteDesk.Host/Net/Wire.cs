using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace RemoteDesk.Host.Net;

/// <summary>Типы сообщений. Полное описание: docs/PROTOCOL.md.</summary>
public enum MsgType : byte
{
    ClientHello = 0x01,
    ServerChallenge = 0x02,
    ClientAuth = 0x03,
    AuthResult = 0x04,

    VideoConfig = 0x10,
    VideoFrame = 0x11,

    MouseMove = 0x20,
    MouseButton = 0x21,
    MouseWheel = 0x22,
    Key = 0x23,
    Text = 0x24,

    Clipboard = 0x30,

    SetMonitor = 0x40,
    SetQuality = 0x41,
    RequestKeyframe = 0x42,

    Ping = 0x50,
    Pong = 0x51,

    Monitors = 0x60,
    Status = 0x61,

    Bye = 0x7F,
}

public readonly record struct Message(MsgType Type, byte[] Payload);

/// <summary>
/// Кадр протокола: [u8 тип][u32 длина, big-endian][payload]. Всё идёт внутри TLS.
/// </summary>
public static class Wire
{
    public const int ProtocolVersion = 1;
    public const int MaxPreAuthPayload = 8 * 1024;
    public const int MaxPayload = 4 * 1024 * 1024;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<Message> ReadAsync(Stream stream, int maxLen, CancellationToken ct)
    {
        var header = new byte[5];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        int len = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));
        if (len < 0 || len > maxLen)
            throw new InvalidDataException($"Недопустимая длина сообщения: {len}");
        var payload = len == 0 ? Array.Empty<byte>() : new byte[len];
        if (len > 0)
            await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        return new Message((MsgType)header[0], payload);
    }

    public static byte[] Encode(MsgType type, ReadOnlySpan<byte> payload)
    {
        var buf = new byte[5 + payload.Length];
        buf[0] = (byte)type;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(1), payload.Length);
        payload.CopyTo(buf.AsSpan(5));
        return buf;
    }

    public static byte[] Encode(MsgType type) => Encode(type, ReadOnlySpan<byte>.Empty);

    public static byte[] EncodeJson<T>(MsgType type, T value) =>
        Encode(type, JsonSerializer.SerializeToUtf8Bytes(value, Json));

    public static byte[] EncodeText(MsgType type, string text) => Encode(type, Encoding.UTF8.GetBytes(text));

    public static T? DecodeJson<T>(byte[] payload) => JsonSerializer.Deserialize<T>(payload, Json);
}

public sealed class ClientHello
{
    public int Proto { get; set; }
    public string Client { get; set; } = "unknown";
    public int MaxWidth { get; set; } = 1920;
    public int Fps { get; set; } = 60;
    public int BitrateKbps { get; set; } = 10_000;
    /// <summary>Id устройства, привязанного по QR. null — вход по паролю.</summary>
    public string? DeviceId { get; set; }
}

public sealed class QualityRequest
{
    public int MaxWidth { get; set; } = 1920;
    public int Fps { get; set; } = 60;
    public int BitrateKbps { get; set; } = 10_000;
}

public sealed class ServerChallenge
{
    public int Proto { get; set; } = Wire.ProtocolVersion;
    public string Host { get; set; } = Environment.MachineName;
    public string Salt { get; set; } = "";
    public int Iterations { get; set; }
    public string Nonce { get; set; } = "";
    /// <summary>"device" — ключ устройства из QR; "password" — PBKDF2 от пароля (salt/iterations).</summary>
    public string Mode { get; set; } = "password";
}

public sealed class AuthResultDto
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public int RetryAfterSec { get; set; }
    public string? Host { get; set; }
    /// <summary>Актуальные адреса ПК (домашняя сеть + внешний адрес/IPv6): телефон обновляет свой список.</summary>
    public List<string>? Addresses { get; set; }
}

public sealed class MonitorDto
{
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public bool Primary { get; set; }
}

public sealed class MonitorsDto
{
    public int Current { get; set; }
    public List<MonitorDto> Monitors { get; set; } = new();
}
