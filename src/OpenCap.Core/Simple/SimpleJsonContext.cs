using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenCap.Core.Simple;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(AiProfile))]
[JsonSerializable(typeof(List<AiProfile>))]
[JsonSerializable(typeof(MeetingMeta))]
[JsonSerializable(typeof(List<SimpleSegment>))]
[JsonSerializable(typeof(SimpleSegment[]))]
public partial class SimpleJsonContext : JsonSerializerContext
{
    public static SimpleJsonContext Utf8 { get; } = new(new JsonSerializerOptions
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });
}
