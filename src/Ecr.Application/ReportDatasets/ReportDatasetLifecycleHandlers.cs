using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Errors;

namespace Ecr.Application.ReportDatasets;

/// <summary>Запит архівації набору.</summary>
/// <param name="Reason">Причина — потрапляє в журнал публікацій.</param>
public sealed record ArchiveReportDatasetRequest(string Reason);

/// <summary>Наслідок архівації.</summary>
/// <param name="DatasetId">Набір.</param>
/// <param name="ViewName">Вʼюха, яку прибрано (імʼя без схеми).</param>
public sealed record ReportDatasetArchivedDto(int DatasetId, string ViewName);

/// <summary>
/// Видалення й архівація звітного набору (картка <c>rds-dataset-delete-archive</c>): чернетку, що ніколи не публікувалась,
/// видаляють цілком; опублікований набір архівують — вʼюха <c>rpt.ds_&lt;Код&gt;</c> зникає, редакції й журнал лишаються.
/// Право — те саме, що на редагування наборів; кожна дія — у журналі публікацій.
/// </summary>
public sealed class ReportDatasetLifecycleHandler(
    IReportDatasetStore store,
    IReportDatasetViewGenerator views,
    IAuditWriter audit,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock)
{
    /// <summary>Потрібне право — як на редагування.</summary>
    public const string Permission = SaveReportDatasetHandler.Permission;

    /// <summary>Тип сутності в журналі публікацій.</summary>
    public const string AuditEntityType = "ReportDataset";

    /// <summary>Видаляє набір, який ніколи не публікувався (разом із чернеткою).</summary>
    public async Task DeleteAsync(int datasetId, CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        var published = await store.WasPublishedAsync(datasetId, ct).ConfigureAwait(false) ?? throw ReportDatasetChecker.NotFound(datasetId);
        var spec = await store.GetDraftAsync(datasetId, ct).ConfigureAwait(false);
        if (published)
        {
            throw Conflict(
                "Опублікований набір не видаляється: його архівують.",
                "err.ECR-RDS-0409.published",
                new Dictionary<string, object?> { ["datasetId"] = datasetId });
        }

        if (!await store.DeleteNeverPublishedAsync(datasetId, ct).ConfigureAwait(false))
        {
            // Тим часом набір опублікували (або його вже видалили): нічого не змінено.
            throw await store.ExistsAsync(datasetId, ct).ConfigureAwait(false)
                ? Conflict("Набір тим часом опублікували.", "err.ECR-RDS-0409.published", new Dictionary<string, object?> { ["datasetId"] = datasetId })
                : ReportDatasetChecker.NotFound(datasetId);
        }

        await audit.WritePublicationEventAsync(
            new PublicationEventRecord(
                clock.UtcNow,
                AuditEntityType,
                datasetId,
                JsonSerializer.Serialize(new { dataset = spec?.Spec.Code, action = "delete" }),
                "Unpublished draft dataset deleted",
                profile.UserId),
            ct).ConfigureAwait(false);
    }

    /// <summary>Архівує набір: прибирає вʼюху, лишає редакції й журнал. Якщо вʼюху читає інший обʼєкт бази — 409 зі списком.</summary>
    public async Task<ReportDatasetArchivedDto> ArchiveAsync(int datasetId, ArchiveReportDatasetRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            throw ReportDatasetChecker.Invalid(
            [
                new DatasetDiagnostic(DatasetDiagnosticLevel.Error, "rds.check.reasonRequired", "A reason is required to archive a dataset."),
            ]);
        }

        var wasPublished = await store.WasPublishedAsync(datasetId, ct).ConfigureAwait(false) ?? throw ReportDatasetChecker.NotFound(datasetId);
        if (!wasPublished)
        {
            throw Conflict(
                "Набір ніколи не публікувався: його видаляють, а не архівують.",
                "err.ECR-RDS-0409.neverPublished",
                new Dictionary<string, object?> { ["datasetId"] = datasetId });
        }

        var code = (await store.GetPublishedAsync(datasetId, ct).ConfigureAwait(false))?.Spec.Code
            ?? (await store.GetDraftAsync(datasetId, ct).ConfigureAwait(false))?.Spec.Code
            ?? throw ReportDatasetChecker.NotFound(datasetId);
        var viewName = ReportDatasetValidator.ViewName(code);

        var result = await views.ArchiveAsync(datasetId, ct).ConfigureAwait(false);
        if (result.Action == "Blocked")
        {
            throw Conflict(
                $"Вʼюху {viewName} читають інші обʼєкти бази: {string.Join(", ", result.Dependants)}.",
                "err.ECR-RDS-0409.inUse",
                new Dictionary<string, object?>
                {
                    ["view"] = viewName,
                    ["dependants"] = result.Dependants,
                    ["dependantsText"] = string.Join(", ", result.Dependants),
                    ["datasetId"] = datasetId,
                });
        }

        if (result.Action != "Archived")
        {
            throw Conflict(
                "Набір зараз перегенеровується іншою сесією; повторіть пізніше.",
                "err.ECR-RDS-0409.busy",
                new Dictionary<string, object?> { ["datasetId"] = datasetId });
        }

        await audit.WritePublicationEventAsync(
            new PublicationEventRecord(
                clock.UtcNow,
                AuditEntityType,
                datasetId,
                JsonSerializer.Serialize(new { dataset = code, action = "archive" }),
                request.Reason.Trim(),
                profile.UserId),
            ct).ConfigureAwait(false);

        return new ReportDatasetArchivedDto(datasetId, viewName);
    }

    private static ConcurrencyConflictException Conflict(string message, string messageKey, Dictionary<string, object?> details)
        => new(ErrorCodes.ReportDatasetConflict, message, new Dictionary<string, object?>(details) { ["messageKey"] = messageKey });
}
