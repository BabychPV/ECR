// src/Ecr.Api/Health/ReportDatasetsHealthCheck.cs
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ecr.Api.Health;

/// <summary>
/// Картка <c>reportdatasets</c> на <c>/health/ready</c>: вʼюхи звітних наборів <c>rpt.ds_*</c> проти опублікованих редакцій
/// (docs/design/report-datasets/PLAN.md, підзадача 1.4).
/// </summary>
/// <remarks>
/// Стан читається з бази щоразу (<c>rpt.usp_DatasetViewState</c>), а не з памʼяті процесу: вʼюху будує і запит публікації,
/// і фонова задача іншого вузла, і DBA руками — правду знає лише каталог бази. Набір, чия опублікована редакція не має
/// своєї вʼюхи (вʼюхи немає, вона від попередньої редакції, імʼя зайняте чужим обʼєктом), — <c>Degraded</c>: звіт читає
/// не те, що опубліковано, але застосунок працює. Збій самого читання стану — теж <c>Degraded</c>, без тексту винятку
/// (картку читає й анонім).
/// F78: a query that reaches its time limit is neither. The usual reason is that the report views are being rebuilt and their definitions are
/// locked; nothing is broken, so the check stays <c>Healthy</c> and says that the state is not known at the moment, like <c>reportviews</c>
/// does while it waits. A build that fails or lasts too long is shown there.
/// </remarks>
public sealed partial class ReportDatasetsHealthCheck(
    IReportDatasetViewGenerator views,
    IUiStringCatalog catalog,
    ICurrentUser currentUser,
    ILogger<ReportDatasetsHealthCheck> logger) : IHealthCheck
{
    /// <summary>Найбільше наборів, названих у тексті картки.</summary>
    private const int MaxListed = 20;

    /// <summary>SqlClient: the command reached its time limit.</summary>
    private const int CommandTimeoutError = -2;

    /// <inheritdoc />
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        IReadOnlyList<DatasetViewState> states;
        try
        {
            states = await views.ViewStatesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SqlException ex) when (ex.Number == CommandTimeoutError)
        {
            return HealthCheckResult.Healthy(await Text(
                "health.reportdatasets.busy",
                "The state of report dataset views is not known at the moment: the database did not answer in time. This is usual while report "
                + "views are being rebuilt; the next check asks again.",
                null,
                cancellationToken).ConfigureAwait(false));
        }
        catch (SqlException ex)
        {
            LogStateUnavailable(logger, ex);
            var unknown = await Text(
                "health.reportdatasets.unknown",
                "The state of report dataset views could not be read. See the application log.",
                null,
                cancellationToken).ConfigureAwait(false);
            return HealthCheckResult.Degraded(unknown);
        }

        var behind = states.Where(s => !s.IsCurrent).ToList();
        if (behind.Count == 0)
        {
            var ok = await Text(
                "health.reportdatasets.ok", "Report dataset views (rpt.ds_*) match the published revisions.", null, cancellationToken)
                .ConfigureAwait(false);
            return HealthCheckResult.Healthy(
                ok,
                new Dictionary<string, object>(StringComparer.Ordinal) { ["datasets"] = states.Count });
        }

        var details = string.Join(
            ", ",
            behind.Take(MaxListed).Select(s => string.Create(
                CultureInfo.InvariantCulture,
                $"rpt.{s.ViewName} ({s.State}, revision {s.PublishedRevision})")));
        if (behind.Count > MaxListed)
        {
            details += ", …";
        }

        var stale = await Text(
            "health.reportdatasets.stale",
            "Some report datasets have a published revision without its view, so reports read the previous revision or nothing: "
            + "{details}. Open the dataset, check its description and publish again, or run EXEC rpt.usp_GenerateDatasetViews.",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["details"] = details },
            cancellationToken).ConfigureAwait(false);
        return HealthCheckResult.Degraded(
            stale,
            data: new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["datasets"] = states.Count,
                ["behind"] = behind.Count,
                ["views"] = string.Join(", ", behind.Take(MaxListed).Select(s => s.ViewName)),
            });
    }

    private Task<string> Text(
        string key, string fallback, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct)
        => HealthCatalogText.ResolveAsync(catalog, currentUser, key, fallback, parameters, ct);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "ReportDatasetsHealthCheck: стан вʼюх звітних наборів не прочитано (rpt.usp_DatasetViewState). Перевірте, що скрипт 17-rpt-datasets.sql виконано і службі видано EXECUTE.")]
    private static partial void LogStateUnavailable(ILogger logger, Exception exception);
}
