using System.Text.Json;
using Ecr.Domain.Enums;

namespace Ecr.TestKit;

/// <summary>The cases of <c>shared-number-checks.json</c>: which check decides about a number shared by the year.</summary>
public static class SharedNumberCases
{
    /// <summary>One check of a month.</summary>
    /// <param name="Month">Month of the year, 1-12.</param>
    /// <param name="At">Hour of the check.</param>
    /// <param name="Rows">Rows of the shared numbers it found, with what it calls each.</param>
    /// <param name="Submitted">The sheet of the month is submitted.</param>
    /// <param name="HasTables">The month has tables of the sheet.</param>
    public sealed record Check(int Month, int At, IReadOnlyList<(string Row, ValidationSeverity Severity)> Rows, bool Submitted, bool HasTables);

    /// <summary>Names of the cases.</summary>
    public static IEnumerable<string> Names()
    {
        using var file = Open();
        return [.. file.RootElement.GetProperty("cases").EnumerateArray().Select(c => c.GetProperty("name").GetString()!)];
    }

    /// <summary>One case: its checks in the order they are saved, and the numbers of the year.</summary>
    /// <param name="name">Name of the case.</param>
    public static (IReadOnlyList<Check> Checks, int Errors, int Warnings) Of(string name)
    {
        using var file = Open();
        var one = file.RootElement.GetProperty("cases").EnumerateArray().Single(c => c.GetProperty("name").GetString() == name);
        var checks = one.GetProperty("checks").EnumerateArray().Select(c => new Check(
            c.GetProperty("month").GetInt32(),
            c.GetProperty("at").GetInt32(),
            [.. c.EnumerateObject().Where(p => p.Name.StartsWith('R')).Select(p => (p.Name, Enum.Parse<ValidationSeverity>(p.Value.GetString()!)))],
            c.TryGetProperty("submitted", out _),
            !c.TryGetProperty("noTables", out _))).ToList();
        return (checks, one.GetProperty("expected")[0].GetInt32(), one.GetProperty("expected")[1].GetInt32());
    }

    private static JsonDocument Open() => JsonDocument.Parse(File.ReadAllText(TestFixtures.Path("shared-number-checks.json")));
}
