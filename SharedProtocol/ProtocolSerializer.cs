using System.Text;
using System.Text.Json;

namespace NexaLink.SharedProtocol;

/// <summary>
/// Strict, bounded JSON serializer for NexaLink protocol messages.
/// Rejects oversized payloads, unsupported protocol versions, and malformed inputs without throwing unhandled exceptions.
/// </summary>
public static class ProtocolSerializer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = null,
        WriteIndented = false,
        MaxDepth = 8,
        AllowTrailingCommas = false
    };

    public static byte[] SerializeControl(ControlMessage message)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
        if (bytes.Length > ProtocolConstants.MaxControlMessageBytes)
        {
            throw new InvalidOperationException("Control message exceeds maximum allowed payload size.");
        }
        return bytes;
    }

    public static bool TryDeserializeControl(ReadOnlySpan<byte> utf8Bytes, out ControlMessage? message, out string error)
    {
        message = null;
        error = string.Empty;

        if (utf8Bytes.IsEmpty || utf8Bytes.Length > ProtocolConstants.MaxControlMessageBytes)
        {
            error = $"Control payload size out of bounds ({utf8Bytes.Length} bytes).";
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<ControlMessage>(utf8Bytes, JsonOptions);
            if (parsed is null || parsed.Version != ProtocolConstants.ProtocolVersion)
            {
                error = "Unsupported or null protocol version.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(parsed.Type) || parsed.Type.Length > 32)
            {
                error = "Invalid control message type.";
                return false;
            }

            if (parsed.Text is not null && Encoding.UTF8.GetByteCount(parsed.Text) > ProtocolConstants.MaxClipboardTextBytes)
            {
                error = "Text payload exceeds maximum allowed size.";
                return false;
            }

            if (double.IsNaN(parsed.X) || double.IsInfinity(parsed.X) ||
                double.IsNaN(parsed.Y) || double.IsInfinity(parsed.Y) ||
                double.IsNaN(parsed.DeltaX) || double.IsInfinity(parsed.DeltaX) ||
                double.IsNaN(parsed.DeltaY) || double.IsInfinity(parsed.DeltaY))
            {
                error = "Invalid floating point coordinates.";
                return false;
            }

            message = parsed;
            return true;
        }
        catch (JsonException)
        {
            error = "Malformed JSON in control message.";
            return false;
        }
    }

    public static byte[] SerializeSignaling(SignalingEnvelope envelope)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, JsonOptions);
        if (bytes.Length > ProtocolConstants.MaxSignalingMessageBytes)
        {
            throw new InvalidOperationException("Signaling message exceeds maximum allowed payload size.");
        }
        return bytes;
    }

    public static bool TryDeserializeSignaling(ReadOnlySpan<byte> utf8Bytes, out SignalingEnvelope? envelope, out string error)
    {
        envelope = null;
        error = string.Empty;

        if (utf8Bytes.IsEmpty || utf8Bytes.Length > ProtocolConstants.MaxSignalingMessageBytes)
        {
            error = $"Signaling payload size out of bounds ({utf8Bytes.Length} bytes).";
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<SignalingEnvelope>(utf8Bytes, JsonOptions);
            if (parsed is null || parsed.Version != ProtocolConstants.ProtocolVersion)
            {
                error = "Unsupported or null signaling protocol version.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(parsed.Type) || parsed.Type.Length > 48)
            {
                error = "Invalid signaling message type.";
                return false;
            }

            envelope = parsed;
            return true;
        }
        catch (JsonException)
        {
            error = "Malformed JSON in signaling message.";
            return false;
        }
    }

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);

    public static bool TryDeserialize<T>(string json, int maxBytes, out T? result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(json) || Encoding.UTF8.GetByteCount(json) > maxBytes)
            return false;

        try
        {
            result = JsonSerializer.Deserialize<T>(json, JsonOptions);
            return result is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
