using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.ValueObjects;
using NamedMonths = Ecr.Application.Documents.NamedMonths;

namespace Ecr.Application.Integration;

/// <summary>
/// The months a job of a document names, for one reader: those the reader does not see are "…" (<see cref="NamedMonths"/>). A job is
/// written without knowing who will read it, so this is asked at reading. For one request.
/// </summary>
/// <param name="access">Access decisions.</param>
/// <param name="profile">Rights of the reader.</param>
/// <param name="documents">Where the sheets of a document are read; <c>null</c> - factories of tests.</param>
internal sealed partial class JobMonthsByRight(IAccessDecisionService access, AccessProfile profile, IDocumentStore? documents)
{
    /// <summary>Parameters of a job message whose value is a month or a list of months.</summary>
    private static readonly string[] MonthParameters = ["months", "periods", "period", "periodKey", "month", MessageNames.SheetMonths];

    /// <summary>The parameter with the reason of an attempt that is going to be repeated: a sentence, not a list of months.</summary>
    private const string PlainReason = "error";

    /// <summary>Messages whose number is the number of the months they name.</summary>
    private static readonly string[] CountsItsMonths = ["jobs.recalcSkippedUnchanged", "jobs.recalcSkippedUnchangedWithLog"];

    /// <summary>A longer run of months is not a month text of ours.</summary>
    private const int MaxRange = 120;

    private const char RangeMark = '–';

    private readonly Dictionary<long, DocumentReadScope> _scopes = [];
    private readonly Dictionary<long, IReadOnlyCollection<int>?> _sheets = [];
    private readonly HashSet<long> _gone = [];

    /// <summary>Reads the limits of all documents whose jobs name months at once: a list costs the same commands for one document and for a page.</summary>
    /// <param name="jobs">Stored message and document of each job of the list.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task ReadLimitsAsync(IEnumerable<(string? Message, long? DocumentId)> jobs, CancellationToken ct)
    {
        if (!DocumentSheetVisibility.HasRestrictions(profile))
        {
            return;
        }

        var ids = jobs
            .Where(j => j.DocumentId is not null && (NamesMonths(j.Message) || (j.Message is { } text && PlainMonth().IsMatch(text))))
            .Select(j => j.DocumentId!.Value).Distinct().ToList();
        if (ids.Count == 0)
        {
            return;
        }

        var scopes = await access.ReadScopesAsync(profile, ids, ct).ConfigureAwait(false);
        var sheets = documents is null ? null : await documents.GetIncludedSheetIdsOfDocumentsAsync(ids, ct).ConfigureAwait(false);
        foreach (var id in ids)
        {
            if (scopes.TryGetValue(id, out var scope))
            {
                _scopes[id] = scope;
                _sheets[id] = sheets is not null && sheets.TryGetValue(id, out var included) && included.Count > 0 ? included : null;
            }
            else
            {
                _gone.Add(id); // deleted after the job, see SeesAsync
            }
        }
    }

    /// <summary>Whether a stored message names a month or another period.</summary>
    /// <param name="raw">Stored message (or stored error) of the job.</param>
    internal static bool NamesMonths(string? raw) => JobProgressMessageCodec.TryDecode(raw, out var envelope) && NamesMonths(envelope);

    private static bool NamesMonths(JobProgressMessageEnvelope envelope)
        => envelope.Params?.Keys.Any(IsMonthParameter) == true || (envelope.Inner is not null && NamesMonths(envelope.Inner));

    /// <summary>A name is stored once for each language: sheetMonths, sheetMonths@ru.</summary>
    private static bool IsMonthParameter(string name) => MonthParameters.Contains(name.Split('@')[0], StringComparer.Ordinal);

    /// <summary>
    /// The stored message without the months the reader does not see; anything else is returned as it is. A reason that was stored as a plain
    /// sentence, not as a key with parameters, has its months in the text.
    /// </summary>
    /// <param name="raw">Stored message (or stored error) of the job.</param>
    /// <param name="documentId">Document of the job; <c>null</c> - not a job of a document.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<string?> MessageAsync(string? raw, long? documentId, CancellationToken ct)
    {
        if (raw is null || documentId is not { } document || !DocumentSheetVisibility.HasRestrictions(profile))
        {
            return raw;
        }

        if (!JobProgressMessageCodec.TryDecode(raw, out var envelope))
        {
            return await PlainAsync(raw, document, ct).ConfigureAwait(false);
        }

        var shown = await EnvelopeAsync(envelope, document, ct).ConfigureAwait(false);
        return ReferenceEquals(shown, envelope) ? raw : JobProgressMessageCodec.Encode(shown);
    }

    /// <summary>The sentence with "…" instead of each month the reader does not see.</summary>
    private async Task<string> PlainAsync(string text, long documentId, CancellationToken ct)
    {
        var shown = new System.Text.StringBuilder(text);
        foreach (var match in PlainMonth().Matches(text).Reverse())
        {
            if (MonthsOf(match.Value) is not [var month] || !await SeesAsync(documentId, month, ct).ConfigureAwait(false))
            {
                shown.Remove(match.Index, match.Length).Insert(match.Index, NamedMonths.Hidden);
            }
        }

        return shown.ToString();
    }

    /// <summary>A month in a sentence: <c>202603</c>, <c>2026-03</c> or <c>03.2026</c>, not a part of a longer number.</summary>
    [GeneratedRegex(@"(?<![\d.\-])(?:20\d{2}-?(?:0[1-9]|1[0-2])|(?:0[1-9]|1[0-2])\.20\d{2})(?!\d)", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PlainMonth();

    /// <summary>Of the months, those the reader sees.</summary>
    /// <param name="periodKeys">Months.</param>
    /// <param name="documentId">Document of the job.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<IReadOnlyList<int>> SeenAsync(IReadOnlyList<int> periodKeys, long? documentId, CancellationToken ct)
    {
        if (documentId is not { } document || !DocumentSheetVisibility.HasRestrictions(profile))
        {
            return periodKeys;
        }

        var seen = new List<int>(periodKeys.Count);
        foreach (var month in periodKeys)
        {
            if (await SeesAsync(document, month, ct).ConfigureAwait(false))
            {
                seen.Add(month);
            }
        }

        return seen;
    }

    private async Task<JobProgressMessageEnvelope> EnvelopeAsync(
        JobProgressMessageEnvelope envelope, long documentId, CancellationToken ct)
    {
        var inner = envelope.Inner is null ? null : await EnvelopeAsync(envelope.Inner, documentId, ct).ConfigureAwait(false);
        Dictionary<string, string>? changed = null;
        if (envelope.Params is { } parameters)
        {
            foreach (var (name, value) in parameters.Where(p => IsMonthParameter(p.Key) || p.Key == PlainReason))
            {
                var shown = name == PlainReason
                    ? await PlainAsync(value, documentId, ct).ConfigureAwait(false)
                    : await ValueAsync(value, documentId, ct).ConfigureAwait(false);
                if (!string.Equals(shown, value, StringComparison.Ordinal))
                {
                    changed ??= new Dictionary<string, string>(parameters, StringComparer.Ordinal);
                    changed[name] = shown;
                }
            }

            // The number is that of the months the text names.
            if (changed is not null && parameters.ContainsKey("count") && CountsItsMonths.Contains(envelope.Key, StringComparer.Ordinal))
            {
                var named = changed["months"].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Count(m => m != NamedMonths.Hidden);
                changed["count"] = named == 0 ? NamedMonths.Hidden : named.ToString(CultureInfo.InvariantCulture);
            }
        }

        return changed is null && ReferenceEquals(inner, envelope.Inner)
            ? envelope
            : envelope with { Params = changed ?? envelope.Params, Inner = inner };
    }

    /// <summary>
    /// The value with only what the reader sees: <c>2026-01, 2026-02</c>, or months by sheet <c>GAS: 01.2026, 03.2026; OIL: 02.2026</c>, where
    /// the sheet is asked in that month. A part that is not understood is not shown: nobody can say that it may be.
    /// </summary>
    private async Task<string> ValueAsync(string value, long documentId, CancellationToken ct)
    {
        var groups = new List<string>();
        var anyHidden = false;
        foreach (var group in value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var colon = group.LastIndexOf(':');
            var sheet = colon < 0 ? null : group[..colon].Trim();
            var kept = new List<string>();
            foreach (var part in group[(colon + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (await SeesPartAsync(documentId, sheet, part, ct).ConfigureAwait(false))
                {
                    kept.Add(part);
                }
                else
                {
                    anyHidden = true;
                }
            }

            if (kept.Count > 0)
            {
                groups.Add((sheet is null ? string.Empty : sheet + ": ") + string.Join(", ", kept));
            }
        }

        return anyHidden ? NamedMonths.WithHidden(string.Join("; ", groups), anyHidden) : value;
    }

    private async Task<bool> SeesPartAsync(long documentId, string? sheet, string part, CancellationToken ct)
    {
        if (sheet is null && part.Length == 4 && int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            return true; // a year names no month
        }

        if (MonthsOf(part) is not { Count: > 0 } months)
        {
            return false;
        }

        foreach (var month in months)
        {
            if (!await SeesAsync(documentId, sheet, month, ct).ConfigureAwait(false))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary><c>202603</c>, <c>2026-03</c>, <c>03.2026</c> or consecutive months as <c>PermitMonthCoverage</c> writes them; otherwise none.</summary>
    private static List<int>? MonthsOf(string text)
    {
        var ends = text.Split(RangeMark, StringSplitOptions.TrimEntries);
        if (ends.Length == 2)
        {
            // 01.01–31.03.2026: the year of the first day is written only when it is another one.
            ends = [DayMonth(ends[0].Length == 5 && ends[1].Length == 10 ? ends[0] + ends[1][5..] : ends[0]), DayMonth(ends[1])];
        }

        if (ends.Length > 2 || MonthOf(ends[0]) is not { } first || MonthOf(ends[^1]) is not { } last || last < first)
        {
            return null;
        }

        var months = new List<int> { first };
        while (months[^1] < last && months.Count <= MaxRange)
        {
            var next = months[^1] + 1;
            months.Add(next % 100 > 12 ? ((next / 100) + 1) * 100 + 1 : next);
        }

        return months[^1] == last ? months : null;
    }

    private static string DayMonth(string day) => day.Length == 10 && day[2] == '.' && day[5] == '.' ? day[3..] : day;

    private static int? MonthOf(string text)
    {
        var digits = text.Length == 7 && text[4] == '-' ? text.Remove(4, 1)
            : text.Length == 7 && text[2] == '.' ? text[3..] + text[..2]
            : text;
        return digits.Length == 6 && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var month) ? month : null;
    }

    private async Task<bool> SeesAsync(long documentId, string? sheet, int month, CancellationToken ct)
        => await SeesAsync(documentId, month, ct).ConfigureAwait(false)
           && (sheet is null || SheetCodes(_scopes[documentId], sheet) is { Count: > 0 } codes
               && codes.All(_scopes[documentId].InPeriod(new PeriodKey(month)).CanReadSheetCode));

    /// <summary>The sheets a text calls so: by code, or by a name in any language.</summary>
    private static IReadOnlyList<string> SheetCodes(DocumentReadScope scope, string named)
    {
        var sheet = NamedMonths.SheetCodeOf(named);
        return
        [
            .. scope.Snapshot.Sheets
                .Where(s => string.Equals(s.Code, sheet, StringComparison.Ordinal)
                            || s.NameL10n.Values.Values.Any(n => string.Equals(n, sheet, StringComparison.Ordinal)))
                .Select(s => s.Code).Distinct(StringComparer.Ordinal),
        ];
    }

    private async Task<bool> SeesAsync(long documentId, int month, CancellationToken ct)
    {
        if (_gone.Contains(documentId))
        {
            return false;
        }

        try
        {
            if (!_scopes.TryGetValue(documentId, out var scope))
            {
                _scopes[documentId] = scope = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
                _sheets[documentId] = await NamedMonths.SheetsAsync(documents, documentId, ct).ConfigureAwait(false);
            }

            return NamedMonths.MonthOfSheets(scope, month, _sheets[documentId]);
        }
        catch (NotFoundException)
        {
            // The document was deleted after the job: its job stays readable, its months are nobody's to see.
            _gone.Add(documentId);
            return false;
        }
    }
}
