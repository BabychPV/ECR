// src/Ecr.Application/Workflow/OutOfDateRecord.cs
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ecr.Application.Security;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Workflow;

/// <summary>
/// What an approver knew when they approved a sheet that was out of date: the reason of the history row, as facts the screen words in the
/// language of the reader. The names are those of the moment.
/// </summary>
public static class OutOfDateRecord
{
    /// <summary>The word the reason begins with, like those of <see cref="Domain.Entities.Workflow.SourceRefreshWords"/>.</summary>
    public const string Word = "outOfDate";

    /// <summary>Name of the moment the numbers were calculated at, in the facts.</summary>
    public const string CalculatedAtKey = "c";

    /// <summary>Length of the column; what doesn't fit is counted, never cut.</summary>
    public const int MaxLength = 1000;

    /// <summary>Cause of an entry that is a registry: it has no sheet (id 0), and everybody may read it.</summary>
    public const string Registry = "registry";

    private static readonly JsonSerializerOptions Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The reason: whole entries only, the total always there (<c>n</c>), so "and N more" can be said.</summary>
    /// <param name="facts">What the person confirmed.</param>
    public static string Write(OutOfDateFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var entries = facts.Changes
            .Select(c => new Entry(c.SheetDefId, c.SheetCode, c.SheetName.Values, c.PeriodKey, c.ChangedAt, c.ChangedBy, c.Cause))
            .Concat(facts.Behind.Select(b => new Entry(
                b.SheetDefId, b.SheetCode, b.SheetName.Values, null, null, null, b.NeverCalculated ? OutOfDateFacts.NeverCalculated : OutOfDateFacts.NotCalculatedAgain)))
            .Concat(facts.Registries.Select(r => new Entry(0, r.Code, r.Name.Values, null, r.ChangedAt, null, Registry)))
            .ToList();
        for (var kept = entries.Count; ; kept--)
        {
            var text = Text(new Content(facts.State, facts.CalculatedAt, entries.Count, facts.HiddenSheets, entries.Take(kept).ToList()));
            if (text.Length <= MaxLength || kept == 0)
            {
                return text;
            }
        }
    }

    /// <summary>
    /// The same for a reader of the history, who may see less than the approver did: hidden sheets are only counted, and of a sheet seen in
    /// part neither the person nor the time is told, nor the month of a change if the reader does not see the sheet in it.
    /// </summary>
    /// <param name="reason">Reason of a history row; any other text comes back as it is.</param>
    /// <param name="canRead">Whether the reader sees the sheet, also in the month of the change (<c>null</c> - only in that of the approval).</param>
    /// <param name="seesWhole">Whether the reader sees every table and column of it, also in the month of the change (<c>null</c> - not known which).</param>
    public static string? ForReader(string? reason, Func<int, int?, bool> canRead, Func<int, int?, bool> seesWhole)
    {
        ArgumentNullException.ThrowIfNull(canRead);
        ArgumentNullException.ThrowIfNull(seesWhole);
        if (reason is null || !reason.StartsWith(Word + "={", StringComparison.Ordinal) || Read(reason) is not { } content)
        {
            return reason;
        }

        var seen = content.Sheets.Where(e => e.Cause == Registry || canRead(e.Id, null)).ToList();
        var hidden = content.Sheets.Count - seen.Count;
        bool HidesMonth(Entry e) => e.PeriodKey is not null && !canRead(e.Id, e.PeriodKey);
        var parts = seen.Where(e => e.Cause != Registry
                                    && (HidesMonth(e) || ((e.At is not null || e.By is not null) && !seesWhole(e.Id, e.PeriodKey)))).ToList();
        if (hidden == 0 && parts.Count == 0)
        {
            return reason;
        }

        // At the end, by sheet: the entries go by time, so their place would tell it.
        seen = [.. seen.Except(parts), .. parts.OrderBy(e => e.Id).Select(e => e with { At = null, By = null, PeriodKey = HidesMonth(e) ? null : e.PeriodKey })];
        return Text(content with { Total = content.Total - hidden, Hidden = content.Hidden + hidden, Sheets = seen });
    }

    /// <summary>
    /// The same by the limits of the reader. A sheet is asked in the month of the row and in that of the change; one of a version that the project uses no more
    /// is found by its code, and when there is none, only who has nothing closed in those months is told of it.
    /// </summary>
    /// <param name="reason">Reason of a history row.</param>
    /// <param name="scope">Limits of the reader in the document, for no month.</param>
    /// <param name="periodKey">Month of the row.</param>
    public static string? ForReader(string? reason, DocumentReadScope scope, int periodKey)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var codes = SheetsOf(reason).DistinctBy(s => s.SheetDefId).ToDictionary(s => s.SheetDefId, s => s.Code);
        if (codes.Count == 0)
        {
            return reason;
        }

        var readable = scope.InPeriod(new PeriodKey(periodKey));
        bool InAll(int id, Func<int, bool> sees, Func<IEnumerable<DocumentReadScope>> months)
        {
            IReadOnlyCollection<int> asked = readable.SheetCodeOf(id) is not null ? [id] : readable.SheetsUnder(codes[id]);
            return asked.Count > 0 ? asked.All(sees) : !readable.HidesAnything() && months().All(m => !m.HidesAnything());
        }

        IEnumerable<DocumentReadScope> Of(int? month) => month is { } m ? [scope.InPeriod(new PeriodKey(m))] : [];
        return ForReader(
            reason,
            (sheet, month) => InAll(sheet, id => readable.CanReadSheet(id, month), () => Of(month)),
            (sheet, month) => InAll(
                sheet, id => readable.SeesWholeSheet(id, month), () => month is null ? scope.LimitsOfYear(new PeriodKey(periodKey).Year) : Of(month)));
    }

    /// <summary>The sheets the reason names, with the months of their changes; <c>AnyMonth</c> - the time is told, but not the month.</summary>
    /// <param name="reason">Reason of a history row.</param>
    /// <returns>Nothing for any other text.</returns>
    public static IReadOnlyList<(int SheetDefId, string Code, int? PeriodKey, bool AnyMonth)> SheetsOf(string? reason)
        => reason is not null && reason.StartsWith(Word + "={", StringComparison.Ordinal) && Read(reason) is { } content
            ? [.. content.Sheets.Where(e => e.Cause != Registry)
                .Select(e => (e.Id, e.Code, e.PeriodKey, AnyMonth: e.PeriodKey is null && (e.At is not null || e.By is not null)))]
            : [];

    /// <summary>The facts; <c>null</c> - a person wrote a comment that only begins like them.</summary>
    private static Content? Read(string reason)
    {
        try
        {
            return JsonSerializer.Deserialize<Content>(reason[(Word.Length + 1)..], Options) is { State: not null, Sheets: not null } content
                ? content
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Text(Content content) => $"{Word}={JsonSerializer.Serialize(content, Options)}";

    private sealed record Content(
        [property: JsonPropertyName("k")] string State,
        [property: JsonPropertyName(CalculatedAtKey)] DateTime? CalculatedAt,
        [property: JsonPropertyName("n")] int Total,
        [property: JsonPropertyName("h")] int Hidden,
        [property: JsonPropertyName("s")] List<Entry> Sheets);

    private sealed record Entry(
        [property: JsonPropertyName("i")] int Id,
        [property: JsonPropertyName("s")] string Code,
        [property: JsonPropertyName("t")] IReadOnlyDictionary<string, string> Name,
        [property: JsonPropertyName("m")] int? PeriodKey,
        [property: JsonPropertyName("at")] DateTime? At,
        [property: JsonPropertyName("by")] string? By,
        [property: JsonPropertyName("w")] string Cause);
}
