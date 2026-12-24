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

    /// <summary>Key of the entry for every sheet not named.</summary>
    private const string OthersKey = "*";

    /// <summary>As exact as the start of a run in the database.</summary>
    private const string Format = "yyyy-MM-ddTHH:mm:ss.fff";

    private readonly SortedDictionary<int, DateTime> _sheets = [];
    private bool _othersCalculated;
    private DateTime? _othersAt;

    private SheetMoments()
    {
    }

    /// <summary>What a partial run leaves: the moments of the current run before it, and its own start for what it calculated.</summary>
    /// <param name="previous">Current run of the same document and month before it; <c>null</c> - none.</param>
    /// <param name="calculated">Sheets all of whose methodologies the run calculated.</param>
    /// <param name="startedAt">Start of the run.</param>
    public static SheetMoments AfterPartialRun(PreviousRun? previous, IEnumerable<int> calculated, DateTime startedAt)
    {
        ArgumentNullException.ThrowIfNull(calculated);
        var result = Read(previous?.ProfileJson) ?? new SheetMoments
        {
            _othersCalculated = previous is not null,
            _othersAt = previous is { Full: true } ? previous.StartedAt : null,
        };
        foreach (var sheet in calculated)
        {
            result._sheets[sheet] = startedAt;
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

    /// <summary>Whether the sheet was calculated, and since when its numbers hold; <c>At</c> is <c>null</c> when that isn't known.</summary>
    /// <param name="sheetDefId">Sheet.</param>
    public (bool Calculated, DateTime? At) Of(int sheetDefId)
        => _sheets.TryGetValue(sheetDefId, out var at) ? (true, at) : (_othersCalculated, _othersAt);

    /// <summary>The value for the profile.</summary>
    public IReadOnlyDictionary<string, string?> ToProfile()
    {
        var result = _sheets.ToDictionary(p => p.Key.ToString(CultureInfo.InvariantCulture), p => (string?)Text(p.Value), StringComparer.Ordinal);
        if (_othersCalculated)
        {
            result[OthersKey] = _othersAt is { } at ? Text(at) : null;
        }

        return result;
    }

    private static SheetMoments Parse(JsonElement sheets)
    {
        var result = new SheetMoments();
        foreach (var entry in sheets.EnumerateObject())
        {
            DateTime? at = entry.Value.ValueKind == JsonValueKind.String
                           && DateTime.TryParseExact(
                               entry.Value.GetString(), Format, CultureInfo.InvariantCulture,
                               DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
                ? parsed
                : null;
            if (entry.Name == OthersKey)
            {
                (result._othersCalculated, result._othersAt) = (true, at);
            }
            else if (at is { } known && int.TryParse(entry.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var sheet))
            {
                result._sheets[sheet] = known;
            }
        }

        return result;
    }

    private static string Text(DateTime at) => at.ToString(Format, CultureInfo.InvariantCulture);

    /// <summary>The current run a partial one follows.</summary>
    /// <param name="StartedAt">Its start.</param>
    /// <param name="Full">It calculated the whole month. ⚠ Unknown counts as not full: its sheets stay unknown, never "not calculated".</param>
    /// <param name="ProfileJson">Its profile.</param>
    public sealed record PreviousRun(DateTime StartedAt, bool Full, string? ProfileJson);
}
