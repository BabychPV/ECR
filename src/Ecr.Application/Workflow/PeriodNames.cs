using Ecr.Application.Common;
using Ecr.Application.Ports;

namespace Ecr.Application.Workflow;

/// <summary>
/// Periods of a document as a refusal names them: <c>2026-01</c>, <c>Q1 2026</c>, <c>2026</c>, <c>2026-P05</c> (<see cref="ExportFileName.Period"/>).
/// The number in a key is a month only in a project of months.
/// </summary>
/// <remarks>
/// The kind of the periods is read when the first name is written, so only a refusal pays for it, and once for all sheets and months of the
/// request (one command). Not known (test factories) - the periods are written as months.
/// </remarks>
/// <param name="periods">Periods; <c>null</c> - the kind is not known.</param>
/// <param name="documentId">Document.</param>
public sealed class PeriodNames(IPeriodStore? periods, long documentId)
{
    private (string? Kind, bool Asked) _kind;

    /// <summary>Periods as a text: <c>2026-01, 2026-02</c>.</summary>
    /// <param name="names">Names of the periods of the document; <c>null</c> - the kind is not known.</param>
    /// <param name="periodKeys">Keys of the periods.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<string> TextAsync(PeriodNames? names, IEnumerable<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);

        var kind = names is null ? null : await names.KindAsync(ct).ConfigureAwait(false);
        return string.Join(", ", periodKeys.Select(key => ExportFileName.Period(key, kind ?? nameof(Domain.Enums.PeriodKind.Monthly))));
    }

    private async Task<string?> KindAsync(CancellationToken ct)
    {
        if (!_kind.Asked)
        {
            var kind = periods is null ? null : await periods.FindPeriodKindAsync(documentId, ct).ConfigureAwait(false);
            _kind = (kind?.ToString(), true);
        }

        return _kind.Kind;
    }
}
