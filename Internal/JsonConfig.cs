using System.Text.Json;
using System.Text.Json.Serialization;

namespace LogTide.SDK.Internal;

/// <summary>
/// JSON serialization options for the SDK.
/// </summary>
internal static class JsonConfig
{
    /// <summary>
    /// Default JSON serializer options.
    /// </summary>
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        Converters =
        {
            new SafeIntegerConverter<long>(), new SafeIntegerConverter<ulong>(), new SafeIntegerConverter<Int128>(),
            new SafeIntegerConverter<UInt128>(), new SafeIntegerConverter<System.Numerics.BigInteger>(),
            new TupleConverterFactory(),
        },
    };
}
