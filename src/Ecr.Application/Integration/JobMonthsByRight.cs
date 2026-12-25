using System.Globalization;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;

namespace Ecr.Application.Integration;

/// <summary>
/// The months a job of a document names, for one reader: those the reader does not see are "…" (<see cref="NamedMonths"/>). A job is
/// written without knowing who will read it, so this is asked at reading. For one request.
/// </summary>
/// <param name="access">Access decisions.</param>
/// <param name="profile">Rights of the reader.</param>
internal sealed class JobMonthsByRight(IAccessDecisionService access, AccessProfile profile)
{
    /// <summary>Parameters of a job message whose value is a month or a list of months.</summary>
    private static readonly string[] MonthParameters = ["months", "periods", "period", "periodKey"];

    private readonly Func<long, int, CancellationToken, Task<bool>> _sees = NamedMonths.For(access, profile);
    private readonly HashSet<long> _gone = [];

    /// <summary>The stored message without the months the reader does not see; anything else is returned as it is.</summary>
    /// <param name="raw">Stored message (or stored error) of the job.</param>
    /// <param name="documentId">Document of the job; <c>null</c> - not a job of a document.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<string?> MessageAsync(string? raw, long? documentId, CancellationToken ct)
    {
        if (documentId is not { } document
            || !DocumentSheetVisibility.HasRestrictions(profile)
            || !JobProgressMessageCodec.TryDecode(raw, out var envelope))
        {
            return raw;
        }

        var shown = await EnvelopeAsync(envelope, document, ct).ConfigureAwait(false);
        return ReferenceEquals(shown, envelope) ? raw : JobProgressMessageCodec.Encode(shown);
    }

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
        foreach (var name in MonthParameters)
        {
            if (envelope.Params is { } parameters && parameters.TryGetValue(name, out var value))
            {
                var shown = await ValueAsync(value, documentId, ct).ConfigureAwait(false);
                if (!string.Equals(shown, value, StringComparison.Ordinal))
                {
                    changed ??= new Dictionary<string, string>(parameters, StringComparer.Ordinal);
                    changed[name] = shown;
                }
            }
        }

        return changed is null && ReferenceEquals(inner, envelope.Inner)
            ? envelope
            : envelope with { Params = changed ?? envelope.Params, Inner = inner };
    }

    private async Task<string> ValueAsync(string value, long documentId, CancellationToken ct)
    {
        var kept = new List<string>();
        var anyHidden = false;
        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (MonthOf(part) is { } month && !await SeesAsync(documentId, month, ct).ConfigureAwait(false))
            {
                anyHidden = true;
            }
            else
            {
                kept.Add(part);
            }
        }

        return anyHidden ? NamedMonths.WithHidden(string.Join(", ", kept), anyHidden) : value;
    }

    /// <summary><c>202603</c> or <c>2026-03</c>; a year or any other text is not a month.</summary>
    private static int? MonthOf(string text)
    {
        var digits = text.Length == 7 && text[4] == '-' ? text.Remove(4, 1) : text;
        return digits.Length == 6 && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var month) ? month : null;
    }

    private async Task<bool> SeesAsync(long documentId, int month, CancellationToken ct)
    {
        if (_gone.Contains(documentId))
        {
            return false;
        }

        try
        {
            return await _sees(documentId, month, ct).ConfigureAwait(false);
        }
        catch (NotFoundException)
        {
            // The document was deleted after the job: its job stays readable, its months are nobody's to see.
            _gone.Add(documentId);
            return false;
        }
    }
}
