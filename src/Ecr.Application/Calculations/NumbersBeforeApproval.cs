// src/Ecr.Application/Calculations/NumbersBeforeApproval.cs
using System.Text.Json;

namespace Ecr.Application.Calculations;

/// <summary>
/// For each sheet with an approved month: when the sheets were calculated before that approval. Every run of the first month of a year writes it into its
/// profile and takes it over from the run before it.
/// </summary>
/// <remarks>
/// <para>
/// A number of the year is approved with a month of the year, and kept with it when something it reads has changed since it was calculated. That moment is
/// known from the current run only, and the next run replaces it: a run after the approval says nothing about the approved number, so without this record
/// a registry changed at any time since the document was created would count as changed.
/// </para>
/// <para>
/// ⛔ A moment may be older than the last calculation before the approval, never younger: older only keeps a number that could have followed the open months.
/// </para>
/// <para>Bounded: a sheet with an approved month once, and the entries of <see cref="NumbersSince"/> once for all sheets that share them.</para>
/// </remarks>
public sealed class NumbersBeforeApproval
{
    /// <summary>Key in the profile of a run: a list of groups.</summary>
    public const string ProfileKey = "numbersBeforeApproval";

    /// <summary>Key of a group: the sheets with an approved month.</summary>
    public const string SheetsKey = "sheets";

    /// <summary>Key of a group: since when each sheet held its numbers then (<see cref="NumbersSince"/>).</summary>
    public const string NumbersKey = "numbers";

    private readonly SortedDictionary<int, NumbersSince> _sheets = [];

    private NumbersBeforeApproval()
    {
    }

    /// <summary>Nothing is recorded.</summary>
    public bool IsEmpty => _sheets.Count == 0;

    /// <summary>What was known of the numbers when a month of the sheet was approved; <c>null</c> - nothing.</summary>
    /// <param name="sheetDefId">Sheet with an approved month.</param>
    public NumbersSince? Of(int sheetDefId) => _sheets.GetValueOrDefault(sheetDefId);

    /// <summary>What a run hands on.</summary>
    /// <param name="previous">Current run of the same document and month before it; <c>null</c> - none.</param>
    /// <param name="approvedAt">Sheet → the oldest approval of its months that are approved now.</param>
    /// <param name="margin">How much earlier than the approval a run has to have ended: its moments come from another clock.</param>
    public static NumbersBeforeApproval After(
        SheetMoments.PreviousRun? previous, IReadOnlyDictionary<int, DateTime> approvedAt, TimeSpan margin)
    {
        ArgumentNullException.ThrowIfNull(approvedAt);
        var result = new NumbersBeforeApproval();
        if (previous is null || approvedAt.Count == 0)
        {
            return result;
        }

        // A run that ended after the approval may have left the sheet out or have written another number: then what it took over counts.
        var last = NumbersSince.AfterPart(previous);
        var older = Read(previous.ProfileJson);
        foreach (var (sheet, at) in approvedAt)
        {
            if (previous.FinishedAt is { } ended && ended <= at - margin && last.Of(sheet) is not null)
            {
                result._sheets[sheet] = last;
            }
            else if (older?.Of(sheet) is { } taken)
            {
                result._sheets[sheet] = taken;
            }
        }

        return result;
    }

    /// <summary>What a run has recorded; <c>null</c> - nothing.</summary>
    /// <param name="profileJson">Profile of the run.</param>
    public static NumbersBeforeApproval? Read(string? profileJson)
    {
        if (string.IsNullOrWhiteSpace(profileJson))
        {
            return null;
        }

        try
        {
            using var parsed = JsonDocument.Parse(profileJson);
            return parsed.RootElement.ValueKind == JsonValueKind.Object
                   && parsed.RootElement.TryGetProperty(ProfileKey, out var groups) && groups.ValueKind == JsonValueKind.Array
                ? Parse(groups)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The value for the profile. ⚠ <c>FullCalculation.RecordedBeforeApproval</c> reads it in SQL.</summary>
    public IReadOnlyList<IReadOnlyDictionary<string, object>> ToProfile()
        => [.. _sheets
            .GroupBy(s => s.Value, s => s.Key)
            .Select(group => new Dictionary<string, object>(StringComparer.Ordinal)
            {
                [SheetsKey] = group.ToList(),
                [NumbersKey] = group.Key.ToProfile(),
            })];

    private static NumbersBeforeApproval Parse(JsonElement groups)
    {
        var result = new NumbersBeforeApproval();
        foreach (var group in groups.EnumerateArray())
        {
            if (group.ValueKind != JsonValueKind.Object
                || !group.TryGetProperty(SheetsKey, out var sheets) || sheets.ValueKind != JsonValueKind.Array
                || !group.TryGetProperty(NumbersKey, out var entries) || NumbersSince.ReadEntries(entries.GetRawText()) is not { } numbers)
            {
                continue;
            }

            foreach (var sheet in sheets.EnumerateArray())
            {
                if (sheet.ValueKind == JsonValueKind.Number && sheet.TryGetInt32(out var id))
                {
                    result._sheets[id] = numbers;
                }
            }
        }

        return result;
    }
}
