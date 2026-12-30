using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SilverModManager.Sdk.Hashes;

internal class Sha256JsonConverter : JsonConverter<Sha256Value>
{
    public override Sha256Value Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
            throw new JsonException($"Expected string token for SHA-256 value, got {reader.TokenType}.");

        var hex = reader.GetString();
        if (hex is null || !Sha256Value.TryParse(hex, out var value))
            throw new JsonException($"Invalid SHA-256 hex string: expected {Sha256Value.HexStringSize} hex characters.");

        return value;
    }

    public override void Write(Utf8JsonWriter writer, Sha256Value value, JsonSerializerOptions options)
    {
        Span<char> hex = stackalloc char[Sha256Value.HexStringSize];

        var numWritten = value.ToHex(hex);
        Debug.Assert(numWritten == hex.Length, "entire span should be written to");

        writer.WriteStringValue(hex);
    }
}
