using System;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TODOLISTAPI.Services.Json;

/// <summary>
/// JSON format for every DateTime: Pakistan time with an explicit +05:00
/// designator (e.g. "2026-12-30T14:05:09.000+05:00").
///
/// Writing: the value is normalised to PKT and written with the offset, so a
/// client never has to guess the zone.
/// Reading: a value with an offset is converted to PKT; a value without one is
/// already PKT.
/// </summary>
public sealed class PakistanDateTimeJsonConverter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var text = reader.GetString();
        if (string.IsNullOrWhiteSpace(text) ||
            !DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            throw new JsonException($"Invalid date/time value '{text}'.");
        }

        return AppClock.ToPkt(parsed);
    }

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
        writer.WriteStringValue(AppClock.ToIsoString(value));
}
