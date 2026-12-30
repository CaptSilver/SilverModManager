using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SilverModManager.Sdk.Hashes;

internal class Md5JsonConverter : JsonConverter<Md5Value>
{
    public override Md5Value Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
            throw new JsonException($"Expected string token for MD5 value, got {reader.TokenType}.");

        var hex = reader.GetString();
        if (hex is null || !Md5Value.TryParse(hex, out var value))
            throw new JsonException($"Invalid MD5 hex string: expected {Md5Value.HexStringSize} hex characters.");

        return value;
    }

    public override void Write(Utf8JsonWriter writer, Md5Value value, JsonSerializerOptions options)
    {
        Span<char> hex = stackalloc char[Md5Value.HexStringSize];

        var numWritten = value.ToHex(hex);
        Debug.Assert(numWritten == hex.Length, "entire span should be written to");

        writer.WriteStringValue(hex);
    }
}
