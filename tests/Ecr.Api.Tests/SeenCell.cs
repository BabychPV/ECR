// tests/Ecr.Api.Tests/SeenCell.cs
using System.Text.Json;

namespace Ecr.Api.Tests;

/// <summary><c>expected</c> of a <c>PATCH …/cells</c> cell: the raw value the slice has just shown, as the page sends it.</summary>
internal static class SeenCell
{
    /// <summary>The value of the cell in the text of a slice.</summary>
    public static object Of(string slice, string rowKey, string columnCode)
        => Of(
            JsonDocument.Parse(slice).RootElement.GetProperty("rows").EnumerateArray()
                .First(r => r.GetProperty("rowKey").GetString() == rowKey),
            columnCode);

    /// <summary>The value of the cell in a row of a slice.</summary>
    public static object Of(JsonElement row, string columnCode)
        => new { value = row.GetProperty("cells").TryGetProperty(columnCode, out var value) ? value : (JsonElement?)null };
}
