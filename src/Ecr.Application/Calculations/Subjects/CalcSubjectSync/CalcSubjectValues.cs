// src/Ecr.Application/Calculations/Subjects/CalcSubjectSync/CalcSubjectValues.cs
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Ecr.Application.Calculations.Subjects.CalcSubjectSync;

/// <summary>
/// ✎ integ-calc-pi-1: значення рядка потоку в <c>ValuesJson</c> — JSON-обʼєкт «колонка → значення» у порядку колонок:
/// число — числом, текст — рядком, <c>NULL</c> — <c>null</c>, дата/час — <c>{"$date":"yyyy-MM-ddTHH:mm:ss.fff"}</c> (щоб
/// прогін повернув саме дату, а не текст). Хеш — SHA-256 цього тексту.
/// </summary>
public static class CalcSubjectValues
{
    /// <summary>Властивість дати.</summary>
    public const string DateProperty = "$date";

    /// <summary>JSON значень у порядку колонок.</summary>
    /// <param name="values">Колонки й значення.</param>
    public static string ToJson(IEnumerable<KeyValuePair<string, object?>> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var (name, value) in values)
            {
                writer.WritePropertyName(name);
                switch (value)
                {
                    case null or DBNull:
                        writer.WriteNullValue();
                        break;
                    case bool b:
                        writer.WriteNumberValue(b ? 1 : 0);
                        break;
                    case decimal m:
                        writer.WriteNumberValue(m);
                        break;
                    case double d when double.IsFinite(d):
                        writer.WriteNumberValue((decimal)d);
                        break;
                    case float f when float.IsFinite(f):
                        writer.WriteNumberValue((decimal)f);
                        break;
                    case byte or short or int or long or sbyte or ushort or uint or ulong:
                        writer.WriteNumberValue(Convert.ToDecimal(value, CultureInfo.InvariantCulture));
                        break;
                    case DateTime t:
                        WriteDate(writer, t);
                        break;
                    case DateTimeOffset o:
                        WriteDate(writer, o.UtcDateTime);
                        break;
                    case DateOnly day:
                        WriteDate(writer, day.ToDateTime(TimeOnly.MinValue));
                        break;
                    default:
                        writer.WriteStringValue(RuleMatcher.Text(value));
                        break;
                }
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>Значення з JSON у порядку колонок.</summary>
    /// <param name="json">Текст <see cref="ToJson"/>.</param>
    public static IReadOnlyList<KeyValuePair<string, object?>> FromJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        using var doc = JsonDocument.Parse(json);
        var result = new List<KeyValuePair<string, object?>>();
        foreach (var property in doc.RootElement.EnumerateObject())
        {
            object? value = property.Value.ValueKind switch
            {
                JsonValueKind.Number => property.Value.GetDecimal(),
                JsonValueKind.String => property.Value.GetString(),
                JsonValueKind.Object when property.Value.TryGetProperty(DateProperty, out var date)
                    => DateTime.ParseExact(date.GetString()!, "yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture, DateTimeStyles.None),
                JsonValueKind.True => 1m,
                JsonValueKind.False => 0m,
                _ => null,
            };
            result.Add(new KeyValuePair<string, object?>(property.Name, value));
        }

        return result;
    }

    /// <summary>SHA-256 тексту, 64 шістнадцяткові символи.</summary>
    /// <param name="json">Текст.</param>
    public static string Hash(string json)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json ?? string.Empty)));

    private static void WriteDate(Utf8JsonWriter writer, DateTime value)
    {
        writer.WriteStartObject();
        writer.WriteString(DateProperty, value.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture));
        writer.WriteEndObject();
    }
}
