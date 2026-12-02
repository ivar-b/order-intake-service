using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using OrderIntake.Domain.Configuration;
using OrderIntake.Domain.Orders;

namespace OrderIntake.Infrastructure.Json;

public static class IntakeJson
{
    public static readonly JsonSerializerOptions Options = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
        options.Converters.Add(new HourMinuteTimeOnlyConverter());
        return options;
    }

    public static CapacityConfig LoadCapacityConfig(string path)
    {
        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<CapacityConfig>(stream, Options)
               ?? throw new InvalidOperationException($"Capacity config '{path}' is empty.");
    }

    /// <summary>
    /// Reads the message file element by element so one malformed message does not sink the batch.
    /// Unparseable elements are returned as <c>null</c> with their raw text.
    /// </summary>
    public static IReadOnlyList<(OrderMessage? Message, string Raw)> LoadMessages(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        });

        var result = new List<(OrderMessage?, string)>();
        foreach (var element in document.RootElement.EnumerateArray())
        {
            var raw = element.GetRawText();
            try
            {
                result.Add((element.Deserialize<OrderMessage>(Options), raw));
            }
            catch (JsonException)
            {
                result.Add((null, raw));
            }
        }

        return result;
    }

    /// <summary>The config uses "HH:mm"; System.Text.Json's built-in TimeOnly expects "HH:mm:ss".</summary>
    private sealed class HourMinuteTimeOnlyConverter : JsonConverter<TimeOnly>
    {
        public override TimeOnly Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            TimeOnly.Parse(reader.GetString()!, CultureInfo.InvariantCulture);

        public override void Write(Utf8JsonWriter writer, TimeOnly value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString("HH:mm", CultureInfo.InvariantCulture));
    }
}
