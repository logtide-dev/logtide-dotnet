using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LogTide.SDK.Internal;

/// <summary>
/// An integer a JSON reader would round (past 2^53) is written as a string, and so is every BigInteger,
/// which has no form of its own.
/// </summary>
internal sealed class SafeIntegerConverter<T> : JsonConverter<T> where T : struct, IBinaryInteger<T>
{
    private static readonly BigInteger Limit = BigInteger.One << 53;

    private static bool AsText(T value) =>
        typeof(T) == typeof(BigInteger) || BigInteger.Abs(BigInteger.CreateChecked(value)) > Limit;

    private static string Text(T value) => value.ToString(null, CultureInfo.InvariantCulture);

    public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var text = reader.TokenType == JsonTokenType.String
            ? reader.GetString()!
            : System.Text.Encoding.UTF8.GetString(reader.HasValueSequence
                ? System.Buffers.BuffersExtensions.ToArray(reader.ValueSequence)
                : reader.ValueSpan);
        return T.Parse(text, CultureInfo.InvariantCulture);
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
    {
        if (AsText(value)) writer.WriteStringValue(Text(value));
        else writer.WriteRawValue(Text(value));
    }

    public override T ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        T.Parse(reader.GetString()!, CultureInfo.InvariantCulture);

    public override void WriteAsPropertyName(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
        writer.WritePropertyName(Text(value));
}

/// <summary>A tuple as the array of its items; the default is an empty object.</summary>
internal sealed class TupleConverterFactory : JsonConverterFactory
{
    public override bool CanConvert(Type typeToConvert) => typeof(ITuple).IsAssignableFrom(typeToConvert);

    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
        (JsonConverter)Activator.CreateInstance(typeof(Converter<>).MakeGenericType(typeToConvert))!;

    private sealed class Converter<T> : JsonConverter<T> where T : ITuple
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
        {
            writer.WriteStartArray();
            for (var i = 0; i < value.Length; i++) JsonSerializer.Serialize(writer, value[i], options);
            writer.WriteEndArray();
        }
    }
}
