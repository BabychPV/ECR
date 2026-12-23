// src/Ecr.Application/Documents/GetRowCalculationStatusHandler.cs
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>
/// ✎ R3 row-active-condition F2 (AC-8): «counted by / not counted by» of ONE row in the current run — read from what the run
/// stored (<c>calc.CalculationRowStatus</c>), the same source as the export column and <c>rpt.v_CalculationRowStatus</c>.
/// </summary>
/// <remarks>
/// ⚠ Right — <c>Calculation.View</c> and document visibility (invisible — 404); a table hidden from the reader — 404, as a
/// missing one (same gate as <see cref="GetCalculationStepsHandler"/>). Information, not an error: a row excluded by some
/// methodologies only is «Partly», not an issue (human 29.11, Q1).
/// </remarks>
public sealed class GetRowCalculationStatusHandler(
    ICalculationRowStatusStore statuses,
    IRowStore rows,
    RowStatusVisibility visibility,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Right to read calculation results (`02-contracts.md` §9).</summary>
    public const string Permission = GetCalculationStepsHandler.Permission;

    /// <summary>Status of the row in the current run.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="tableInstanceId">Table instance of the row.</param>
    /// <param name="rowKey">Row key.</param>
    /// <param name="ct">Cancellation.</param>
    /// <exception cref="NotFoundException">Document invisible, instance foreign or hidden.</exception>
    public async Task<RowCalculationStatusDto> HandleAsync(
        long documentId, int periodKey, long tableInstanceId, string rowKey, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rowKey);

        var profile = await PermissionCheck.RequireInAnyProjectAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        await DocumentVisibility.RequireVisibleAsync(access, profile, documentId, Permission, ct).ConfigureAwait(false);

        var instance = await rows.ResolveTableInstanceAsync(tableInstanceId, ct).ConfigureAwait(false);
        if (instance.DocumentId != documentId)
        {
            throw TableNotFound(documentId, tableInstanceId);
        }

        if (DocumentSheetVisibility.HasRestrictions(profile))
        {
            var scope = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
            var key = new PeriodKey(periodKey);
            var readable = key.IsValid ? scope.InPeriod(key) : scope;
            if (!readable.CanReadTable(instance.TableDefId))
            {
                throw TableNotFound(documentId, tableInstanceId);
            }

            // ⛔ Review MED-3: the status column (or a result column) is hidden from this reader — nothing to say (as «no status»).
            var required = await visibility
                .RequiredColumnsAsync(documentId, [periodKey], [(instance.TemplateVersionId, instance.TableDefId)], ct)
                .ConfigureAwait(false);
            var status = key.IsValid
                ? (await visibility.StatusScopesAsync(documentId, [periodKey], scope, ct).ConfigureAwait(false))[periodKey]
                : scope;
            if (!RowStatusVisibility.CanSee(required, readable, status, instance.TableDefId))
            {
                return From([]);
            }
        }

        var stored = await statuses.ReadCurrentAsync(documentId, periodKey, tableInstanceId, rowKey, ct).ConfigureAwait(false);
        return From(stored);
    }

    /// <summary>Folds the stored rows of ONE row into the DTO (shared with the export).</summary>
    /// <param name="stored">Stored rows of the row (one per methodology).</param>
    public static RowCalculationStatusDto From(IReadOnlyCollection<RowStatusRow> stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        var status = RowCalculationStatusRule.Of(stored.Select(s => s.Reason));
        return new RowCalculationStatusDto(
            status?.ToString(),
            RowCalculationStatusRule.Label(status),
            [.. stored.Where(s => s.Reason == RowCalculationReason.Counted)
                .Select(s => new RowCalculationMethodologyDto(s.MethodologyId, s.MethodologyCode, null))],
            [.. stored.Where(s => s.Reason != RowCalculationReason.Counted)
                .Select(s => new RowCalculationMethodologyDto(
                    s.MethodologyId, s.MethodologyCode,
                    s.Reason == RowCalculationReason.ExcludedEmptyStatus ? "emptyStatus" : "inactive"))]);
    }

    private static NotFoundException TableNotFound(long documentId, long tableInstanceId)
        => new(
            "ECR-DOC-0404",
            $"Таблиці {tableInstanceId} у документі {documentId} немає.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-DOC-0404.document",
                ["documentId"] = documentId.ToString(CultureInfo.InvariantCulture),
                ["tableInstanceId"] = tableInstanceId.ToString(CultureInfo.InvariantCulture),
            });
}

/// <summary>✎ R3 F2 (AC-8): calculation status of a row in the current run.</summary>
/// <param name="Status">
/// <c>Calculated</c>, <c>NotCalculatedInactive</c>, <c>NotCalculatedEmptyStatus</c>, <c>Partly</c>; <c>null</c> — no
/// methodology looked at the row (no rule) or the period was not calculated.
/// </param>
/// <param name="StatusLabel">English label («Calculated», «Not calculated — inactive», …); empty for <c>null</c>.</param>
/// <param name="CountedBy">Methodologies that counted the row.</param>
/// <param name="NotCountedBy">Methodologies that excluded it, with the reason (<c>inactive</c> / <c>emptyStatus</c>).</param>
public sealed record RowCalculationStatusDto(
    string? Status,
    string StatusLabel,
    IReadOnlyList<RowCalculationMethodologyDto> CountedBy,
    IReadOnlyList<RowCalculationMethodologyDto> NotCountedBy);

/// <summary>✎ R3 F2 (AC-8): a methodology in «counted by / not counted by».</summary>
/// <param name="MethodologyId">Methodology.</param>
/// <param name="Code">Its code.</param>
/// <param name="Reason"><c>null</c> — counted; <c>inactive</c> / <c>emptyStatus</c> — why not.</param>
public sealed record RowCalculationMethodologyDto(int MethodologyId, string Code, string? Reason);
