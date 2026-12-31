// src/Ecr.Application/Calculations/NumbersSince.cs
using System.Globalization;
using System.Text.Json;

namespace Ecr.Application.Calculations;

/// <summary>
/// Since when each sheet of a document's month holds its numbers, and since when the open sheets hold the numbers of each other. A run that
/// calculated only a part of the month writes it into its profile; a full run needs none, its start holds for everything.
/// </summary>
/// <remarks>
/// <para>
/// <c>CalculationRun.FullAsOfUtc</c> cannot say it: with one approved sheet no run of the month counts as full, so that moment stands still however often
/// the document is calculated. The runs before the present one are deleted, so what they did has to be handed on.
/// </para>
/// <para>
/// ⚠ Not <see cref="SheetMoments"/>: that one names the sheets with methodologies, and a sheet it does not name counts as never calculated. This one is
/// about the formulas of every sheet, and names only the sheets that differ from the last run of the document.
/// </para>
/// </remarks>
public sealed class NumbersSince
{
    /// <summary>Key in the profile of a run.</summary>
    public const string ProfileKey = "numbersSince";

    /// <summary>Key of <see cref="Document"/>.</summary>
    public const string DocumentKey = "document";

    /// <summary>Key of <see cref="Whole"/>.</summary>
    public const string WholeKey = "whole";

    /// <summary>Key of <see cref="First"/>.</summary>
    public const string FirstKey = "first";

    /// <summary>Key in <see cref="First"/>: start of that run.</summary>
    public const string FirstAtKey = "at";

    /// <summary>Key in <see cref="First"/>: ids of the approvals (<c>wf.ApprovalState</c>) that kept a number made before a change of a registry.</summary>
    public const string FirstHeldKey = "held";

    /// <summary>Key of <see cref="Kept"/>.</summary>
    public const string KeptKey = "kept";

    /// <summary>Key of <see cref="BeforeKept"/>.</summary>
    public const string BeforeKeptKey = "beforeKept";

    /// <summary>As exact as the start of a run in the database.</summary>
    private const string Format = "yyyy-MM-ddTHH:mm:ss.fff";

    /// <summary>Prefix of <see cref="OfYear"/>: the queries look for a sheet by its bare number and don't see it.</summary>
    private const string YearPrefix = "year:";

    private readonly SortedDictionary<int, DateTime?> _sheets = [];
    private readonly SortedDictionary<int, DateTime?> _years = [];

    private NumbersSince(DateTime? document, DateTime? whole)
    {
        Document = document;
        Whole = whole;
    }

    /// <summary>Start of the last run of the document: it calculated every sheet that is not named by itself. <c>null</c> - not known.</summary>
    public DateTime? Document { get; }

    /// <summary>
    /// Every change up to this moment is in the numbers of the open sheets, also in what they read of each other. <c>null</c> - not known. Older than
    /// <see cref="Document"/> once a sheet that run had left out was calculated alone: the others still hold its number of before.
    /// </summary>
    public DateTime? Whole { get; }

    /// <summary>
    /// F406: which approved sheets the FIRST run of the month left behind a registry, as JSON (<see cref="FirstAtKey"/>, <see cref="FirstHeldKey"/>); <c>null</c> -
    /// none, or not known. That run vouches for the month since the earliest such approval, and the moment says nothing of the other approved sheets.
    /// Handed on until a run of the whole month.
    /// </summary>
    public string? First { get; private init; }

    /// <summary>
    /// F419: the run calculated the whole month, but a number all months share stayed as it was for an approved later month. <c>FullAsOfUtc</c> of such a run is
    /// the moment of that approval, for the mark of a changed registry only. Not handed on: the next run says it anew.
    /// </summary>
    public bool Kept { get; private init; }

    /// <summary>
    /// F419: since when the month was vouched for before a kept number moved <c>FullAsOfUtc</c> back; <c>null</c> - not moved. A change up to this moment is
    /// named only where the number is kept: an approved sheet or copy is not behind it. Handed on as long as the moved moment is, until a run of the whole month.
    /// </summary>
    public DateTime? BeforeKept { get; private init; }

    /// <summary>What a run of the whole month leaves that kept a number all months share.</summary>
    /// <param name="startedAt">Start of the run.</param>
    public static NumbersSince OfWholeMonthWithKept(DateTime startedAt) => new(startedAt, startedAt) { Kept = true, BeforeKept = startedAt };

    /// <summary>The same record, of the first run of the month.</summary>
    /// <param name="first">Value of <see cref="First"/>.</param>
    public NumbersSince WithFirst(string first) => With(first, BeforeKept);

    /// <summary>The same record, of a run whose moment a kept number has moved back.</summary>
    /// <param name="before">The moment before that. One that was handed on stays: this run has inherited a moment moved already.</param>
    public NumbersSince WithKept(DateTime before) => With(First, BeforeKept ?? before);

    private NumbersSince With(string? first, DateTime? beforeKept)
    {
        var result = new NumbersSince(Document, Whole) { First = first, Kept = Kept, BeforeKept = beforeKept };
        foreach (var (sheet, at) in _sheets)
        {
            result._sheets[sheet] = at;
        }

        foreach (var (sheet, at) in _years)
        {
            result._years[sheet] = at;
        }

        return result;
    }

    /// <summary>Start of the last run that calculated the formulas of the sheet; <c>null</c> - not known.</summary>
    /// <param name="sheetDefId">Sheet.</param>
    public DateTime? Of(int sheetDefId) => _sheets.TryGetValue(sheetDefId, out var at) ? at : Document;

    /// <summary>
    /// Start of the last run that calculated the numbers the sheet keeps in this month for the whole year; <c>null</c> - not known. A run of the document
    /// calculates them also where the sheet is approved, as long as a month of the year is open (<see cref="Recalculation.SheetWriteRule.WritesYear"/>).
    /// </summary>
    /// <remarks>
    /// The run doesn't look whether one is open: of a year that is approved as a whole nobody asks, and a month that comes back to work is calculated
    /// again, or its lost job is newer than this moment.
    /// </remarks>
    /// <param name="sheetDefId">Sheet.</param>
    public DateTime? OfYear(int sheetDefId) => _years.TryGetValue(sheetDefId, out var at) ? at : Of(sheetDefId);

    /// <summary>What a run of the document leaves that passed over some sheets, and a pass over a month that reads another one.</summary>
    /// <param name="previous">Current run of the same document and month before it; <c>null</c> - none.</param>
    /// <param name="startedAt">Start of the run.</param>
    /// <param name="leftOut">The approved sheets: they keep their numbers.</param>
    public static NumbersSince AfterDocument(SheetMoments.PreviousRun? previous, DateTime startedAt, IEnumerable<int> leftOut)
    {
        ArgumentNullException.ThrowIfNull(leftOut);
        var before = AfterPart(previous);
        var result = new NumbersSince(startedAt, startedAt) { First = before.First, BeforeKept = before.BeforeKept };
        foreach (var sheet in leftOut)
        {
            result._sheets[sheet] = before.Of(sheet);
            result._years[sheet] = startedAt;
        }

        return result;
    }

    /// <summary>What a run of one sheet leaves.</summary>
    /// <param name="previous">As in <see cref="AfterDocument"/>.</param>
    /// <param name="startedAt">Start of the run.</param>
    /// <param name="sheetDefId">The sheet.</param>
    public static NumbersSince AfterSheet(SheetMoments.PreviousRun? previous, DateTime startedAt, int sheetDefId)
    {
        var before = AfterPart(previous);
        var ofSheet = before.Of(sheetDefId);
        var result = new NumbersSince(before.Document, ofSheet is null || ofSheet < before.Whole ? ofSheet : before.Whole)
        {
            First = before.First,
            BeforeKept = before.BeforeKept,
        };
        foreach (var (sheet, at) in before._sheets)
        {
            result._sheets[sheet] = at;
        }

        foreach (var (sheet, at) in before._years.Where(y => y.Key != sheetDefId))
        {
            result._years[sheet] = at;
        }

        result._sheets[sheetDefId] = startedAt;
        return result;
    }

    /// <summary>What a run leaves that calculated no whole sheet: the same as before it.</summary>
    /// <param name="previous">As in <see cref="AfterDocument"/>.</param>
    public static NumbersSince AfterPart(SheetMoments.PreviousRun? previous)
    {
        if (previous is null)
        {
            return new NumbersSince(null, null);
        }

        var recorded = Read(previous.ProfileJson);

        // As FullAsOfUtc is inherited: never later than the inputs of the results that run carried over.
        var before = previous.InputsAsOf < recorded?.BeforeKept ? previous.InputsAsOf : recorded?.BeforeKept;
        return previous.Full
            ? new NumbersSince(previous.StartedAt, previous.StartedAt) { BeforeKept = before }
            : recorded?.With(recorded.First, before) ?? new NumbersSince(null, null);
    }

    /// <summary>What a run has recorded; <c>null</c> - nothing (a full run, or a run from before it was recorded).</summary>
    /// <param name="profileJson">Profile of the run.</param>
    public static NumbersSince? Read(string? profileJson) => Read(profileJson, ofProfile: true);

    /// <summary>As <see cref="Read(string)"/>, from this part of the profile alone.</summary>
    /// <param name="json">Value of <see cref="ProfileKey"/>.</param>
    public static NumbersSince? ReadEntries(string? json) => Read(json, ofProfile: false);

    /// <summary>The value for the profile; a sheet of which nothing is known is <c>false</c>.</summary>
    public IReadOnlyDictionary<string, object> ToProfile()
    {
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        if (Document is { } document)
        {
            result[DocumentKey] = Text(document);
        }

        if (Whole is { } whole)
        {
            result[WholeKey] = Text(whole);
        }

        if (First is { } first)
        {
            using var parsed = JsonDocument.Parse(first);
            result[FirstKey] = parsed.RootElement.Clone();
        }

        if (Kept)
        {
            result[KeptKey] = true;
        }

        if (BeforeKept is { } beforeKept)
        {
            result[BeforeKeptKey] = Text(beforeKept);
        }

        foreach (var (sheet, at) in _sheets)
        {
            result[sheet.ToString(CultureInfo.InvariantCulture)] = at is { } moment ? Text(moment) : false;
        }

        foreach (var (sheet, at) in _years)
        {
            result[YearPrefix + sheet.ToString(CultureInfo.InvariantCulture)] = at is { } moment ? Text(moment) : false;
        }

        return result;
    }

    private static NumbersSince? Read(string? json, bool ofProfile)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var parsed = JsonDocument.Parse(json);
            var entries = parsed.RootElement;
            if (ofProfile && (entries.ValueKind != JsonValueKind.Object || !entries.TryGetProperty(ProfileKey, out entries)))
            {
                return null;
            }

            return entries.ValueKind == JsonValueKind.Object ? Parse(entries) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static NumbersSince Parse(JsonElement entries)
    {
        var result = new NumbersSince(At(entries, DocumentKey), At(entries, WholeKey))
        {
            First = entries.TryGetProperty(FirstKey, out var first) && first.ValueKind == JsonValueKind.Object ? first.GetRawText() : null,
            Kept = entries.TryGetProperty(KeptKey, out var kept) && kept.ValueKind == JsonValueKind.True,
            BeforeKept = At(entries, BeforeKeptKey),
        };
        foreach (var entry in entries.EnumerateObject())
        {
            if (int.TryParse(entry.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var sheet))
            {
                result._sheets[sheet] = At(entry.Value);
            }
            else if (entry.Name.StartsWith(YearPrefix, StringComparison.Ordinal)
                     && int.TryParse(entry.Name.AsSpan(YearPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var ofYear))
            {
                result._years[ofYear] = At(entry.Value);
            }
        }

        return result;
    }

    private static DateTime? At(JsonElement entries, string key) => entries.TryGetProperty(key, out var value) ? At(value) : null;

    private static DateTime? At(JsonElement value)
        => value.ValueKind == JsonValueKind.String
           && DateTime.TryParseExact(
               value.GetString(), Format, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;

    private static string Text(DateTime at) => at.ToString(Format, CultureInfo.InvariantCulture);
}
