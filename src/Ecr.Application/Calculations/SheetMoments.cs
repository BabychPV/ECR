using System.Globalization;
using System.Text.Json;

namespace Ecr.Application.Calculations;

/// <summary>
/// Since when the numbers of each sheet of a document's month hold what was entered. A run that calculated only a part of the month
/// writes it into its profile; a full run needs none, its start holds for every sheet.
/// </summary>
/// <remarks>
/// Without it the last run would answer for sheets it never calculated: the rows of older runs are deleted, and
/// <c>CalculationRun.FullAsOfUtc</c> doesn't move on when a single sheet is calculated.
/// One entry per sheet: methodologies are bound to the tables of the sheet itself, copies of it have no results of their own.
/// </remarks>
public sealed class SheetMoments
{
    /// <summary>Key in the profile of a run.</summary>
    public const string ProfileKey = "sheets";

    /// <summary>As exact as the start of a run in the database.</summary>
    private const string Format = "yyyy-MM-ddTHH:mm:ss.fff";

    private readonly SortedDictionary<int, Moment> _sheets = [];

    private SheetMoments()
    {
    }

    /// <summary>Every sheet that had methodologies in the month when the run was made.</summary>
    public IReadOnlyDictionary<int, Moment> Entries => _sheets;

    /// <summary>What a partial run leaves: its own start for what it calculated, for the rest what the current run before it knew.</summary>
    /// <param name="previous">Current run of the same document and month before it; <c>null</c> - none.</param>
    /// <param name="sheets">Every sheet with methodologies in the month, and whether the run calculated all of them.</param>
    /// <param name="startedAt">Start of the run.</param>
    public static SheetMoments AfterPartialRun(PreviousRun? previous, IReadOnlyDictionary<int, bool> sheets, DateTime startedAt)
    {
        ArgumentNullException.ThrowIfNull(sheets);
        var known = Read(previous?.ProfileJson);
        // A run from before the moments were recorded doesn't say what it calculated. Its start is the best that is known: whatever
        // changes after it is seen, a change it left out before that is not.
        var unnamed = previous is null ? Moment.Never : new Moment(true, previous.StartedAt);
        var result = new SheetMoments();
        foreach (var (sheet, calculated) in sheets)
        {
            result._sheets[sheet] = calculated ? new Moment(true, startedAt) : known?.Of(sheet) ?? unnamed;
        }

        return result;
    }

    /// <summary>The moments a run has recorded; <c>null</c> - none (a full run, or a run from before they were recorded).</summary>
    /// <param name="profileJson">Profile of the run.</param>
    public static SheetMoments? Read(string? profileJson)
    {
        if (string.IsNullOrWhiteSpace(profileJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(profileJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty(ProfileKey, out var sheets)
                ? ReadEntries(sheets.GetRawText())
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>As <see cref="Read"/>, from this part of the profile alone.</summary>
    /// <param name="json">Value of <see cref="ProfileKey"/>.</param>
    public static SheetMoments? ReadEntries(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object ? Parse(document.RootElement) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>What is known of the sheet. One not named had no methodologies then: no run has calculated it.</summary>
    /// <param name="sheetDefId">Sheet.</param>
    public Moment Of(int sheetDefId) => _sheets.GetValueOrDefault(sheetDefId, Moment.Never);

    /// <summary>The value for the profile: the time, or <c>false</c> - never calculated.</summary>
    public IReadOnlyDictionary<string, object?> ToProfile()
        => _sheets.ToDictionary(
            p => p.Key.ToString(CultureInfo.InvariantCulture),
            p => p.Value.Calculated ? (object?)(p.Value.At is { } at ? Text(at) : null) : false,
            StringComparer.Ordinal);

    private static SheetMoments Parse(JsonElement sheets)
    {
        var result = new SheetMoments();
        foreach (var entry in sheets.EnumerateObject())
        {
            if (!int.TryParse(entry.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var sheet))
            {
                continue;
            }

            DateTime? at = entry.Value.ValueKind == JsonValueKind.String
                           && DateTime.TryParseExact(
                               entry.Value.GetString(), Format, CultureInfo.InvariantCulture,
                               DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
                ? parsed
                : null;
            result._sheets[sheet] = new Moment(entry.Value.ValueKind != JsonValueKind.False, at);
        }

        return result;
    }

    private static string Text(DateTime at) => at.ToString(Format, CultureInfo.InvariantCulture);

    /// <summary>What is known of one sheet.</summary>
    /// <param name="Calculated">A run has calculated it.</param>
    /// <param name="At">Since when its numbers hold what was entered; <c>null</c> - never calculated.</param>
    public readonly record struct Moment(bool Calculated, DateTime? At)
    {
        /// <summary>No run has calculated the sheet.</summary>
        public static readonly Moment Never = new(false, null);
    }

    /// <summary>The current run a partial one follows.</summary>
    /// <param name="StartedAt">Its start.</param>
    /// <param name="ProfileJson">Its profile.</param>
    /// <param name="Full">It is known to have calculated the whole month by itself.</param>
    /// <param name="FinishedAt">Its end; <c>null</c> - not known.</param>
    /// <param name="InputsAsOf">Since when it holds the inputs, if it carried older results over; <c>null</c> - it didn't.</param>
    public sealed record PreviousRun(
        DateTime StartedAt, string? ProfileJson, bool Full = false, DateTime? FinishedAt = null, DateTime? InputsAsOf = null);
}
