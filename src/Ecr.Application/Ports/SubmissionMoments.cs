// src/Ecr.Application/Ports/SubmissionMoments.cs
using System.Globalization;
using System.Text.Json;

namespace Ecr.Application.Ports;

/// <summary>The two ends of a submission. What changed in between is not in its numbers, though the submission is later.</summary>
/// <param name="ReadAt">Before the sheet was calculated: a later change may be missing in its numbers.</param>
/// <param name="SubmittedAt">When its numbers were there for others to read: who calculated before may hold the old ones.</param>
/// <param name="Approved">The sheet is approved: no recalculation writes these numbers any more.</param>
public readonly record struct SubmissionMoments(DateTime ReadAt, DateTime SubmittedAt, bool Approved = false);

/// <summary>
/// <see cref="SubmissionMoments.ReadAt"/> as a fact of the submission snapshot, in its JSON about how the numbers were calculated. The shown
/// moment of the submission can't carry it: "changes since the submission" would then count the cells the submission itself has calculated.
/// </summary>
public static class SubmissionReadAt
{
    private const string Key = "readAt";

    /// <summary>
    /// For a submission that began while a registry was being saved: no change counts as contained in its numbers. The moment of that change may be earlier
    /// than anything the submission could name.
    /// </summary>
    public static readonly DateTime BeforeAnyChange = DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);

    /// <summary>The JSON of the snapshot.</summary>
    /// <param name="at">Moment, UTC.</param>
    public static string Write(DateTime at)
        => JsonSerializer.Serialize(new Dictionary<string, string> { [Key] = at.ToString("O", CultureInfo.InvariantCulture) });

    /// <summary>The moment; <c>null</c> for a snapshot without one (written before it was stored).</summary>
    /// <param name="json">The JSON of the snapshot.</param>
    public static DateTime? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        using var facts = JsonDocument.Parse(json);
        return facts.RootElement.ValueKind == JsonValueKind.Object
               && facts.RootElement.TryGetProperty(Key, out var at) && at.ValueKind == JsonValueKind.String
               && DateTime.TryParse(at.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var moment)
            ? moment
            : null;
    }
}
