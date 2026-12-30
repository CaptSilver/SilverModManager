using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SilverModManager.Sdk.Hashes;

/// <summary>
/// Custom JSON converter for <see cref="Crc32Value"/>. We're not using augments here as we want hex strings not
/// the raw base 10 value.
/// </summary>
internal class Crc32JsonConverter : JsonConverter<Crc32Value>
{
    public override Crc32Value Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
            throw new JsonException($"Expected string token for CRC32 value, got {reader.TokenType}.");

        var input = reader.GetString();
        if (input is null || input.Length != sizeof(uint) * 2)
            throw new JsonException($"Invalid CRC32 hex string: expected {sizeof(uint) * 2} hex characters.");

        Span<byte> bytes = stackalloc byte[sizeof(uint)];

        var status = Convert.FromHexString(input, bytes, out _, out _);
        if (status != OperationStatus.Done)
            throw new JsonException($"Invalid CRC32 hex string: status={status}.");

        var value = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        return Crc32Value.From(value);
    }

    public override void Write(Utf8JsonWriter writer, Crc32Value value, JsonSerializerOptions options)
    {
        Span<char> span = stackalloc char[sizeof(uint) * 2];
        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value.Value);

        var success = Convert.TryToHexString(bytes, span, out _);
        Debug.Assert(success);

        writer.WriteStringValue(span);
    }
}
