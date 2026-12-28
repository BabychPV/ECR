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
/// F78: a query that reaches its time limit is neither at first. The usual reason is that the report views are being rebuilt and their
/// definitions are locked; nothing is broken, so the check stays <c>Healthy</c>, says that the state is not known at the moment and writes a
/// warning to the log. If that lasts longer than the longest build (<see cref="ReportDatasetsUnknownSince.Limit"/>), it is <c>Degraded</c>:
/// otherwise a data set without its view would stay unnoticed behind a lock that never ends.
/// </remarks>
public sealed partial class ReportDatasetsHealthCheck(
    IReportDatasetViewGenerator views,
    IUiStringCatalog catalog,
    ICurrentUser currentUser,
    ILogger<ReportDatasetsHealthCheck> logger,
    ReportDatasetsUnknownSince unknownSince,
    HealthResultCache? cache = null) : IHealthCheck
{
    /// <summary>Найбільше наборів, названих у тексті картки.</summary>
    private const int MaxListed = 20;

    /// <summary>SqlClient: the command reached its time limit.</summary>
    private const int CommandTimeoutError = -2;

    /// <inheritdoc />
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        // One query and one connection for many callers at once, as in `SourcesHealthCheck`; the key is the language of the text.
        if (cache is null)
        {
            return await ComputeAsync(cancellationToken).ConfigureAwait(false);
        }

        var language = await catalog.ResolveLanguageAsync(currentUser.Language, cancellationToken).ConfigureAwait(false);
        return await cache.GetOrAddAsync($"ready:reportdatasets:{language}", ComputeAsync, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HealthCheckResult> ComputeAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<DatasetViewState> states;
        try
        {
            states = await views.ViewStatesAsync(cancellationToken).ConfigureAwait(false);
            unknownSince.Answered();
        }
        catch (SqlException ex) when (ex.Number == CommandTimeoutError)
        {
            var (since, tooLong) = unknownSince.Missed();
            LogNoAnswerInTime(logger, since);
            if (tooLong)
            {
                return HealthCheckResult.Degraded(await Unreadable(cancellationToken).ConfigureAwait(false));
            }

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
            return HealthCheckResult.Degraded(await Unreadable(cancellationToken).ConfigureAwait(false));
        }

        var behind = states.Where(s => !s.IsCurrent && !s.IsRebuilding && !s.IsRebuildFailed).ToList();
        if (behind.Count == 0 && states.Any(s => s.IsRebuildFailed))
        {
            return HealthCheckResult.Degraded(
                await Text(
                    "health.reportdatasets.rebuildFailed",
                    "The last rebuild of the report views did not finish, so new documents may be missing in report datasets: {views}. "
                    + "Open the page Jobs, read why the job of the report views failed, and restart it.",
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["views"] = Views(states.Where(s => s.IsRebuildFailed)) },
                    cancellationToken).ConfigureAwait(false),
                data: new Dictionary<string, object>(StringComparer.Ordinal) { ["datasets"] = states.Count });
        }

        if (behind.Count == 0 && states.Any(s => s.IsRebuilding))
        {
            return HealthCheckResult.Healthy(
                await Text(
                    "health.reportdatasets.rebuilding",
                    "The report views are being rebuilt; until this ends, new documents may be missing in report datasets: {views}.",
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["views"] = Views(states.Where(s => s.IsRebuilding)) },
                    cancellationToken).ConfigureAwait(false),
                new Dictionary<string, object>(StringComparer.Ordinal) { ["datasets"] = states.Count });
        }

        if (behind.Count == 0)
        {
            var ok = await Text(
                "health.reportdatasets.ok", "Report dataset views (rpt.ds_*) match the published revisions.", null, cancellationToken)
                .ConfigureAwait(false);
            return HealthCheckResult.Healthy(
                ok,
                new Dictionary<string, object>(StringComparer.Ordinal) { ["datasets"] = states.Count });
        }

        var details = Listed(behind.Select(s => string.Create(
            CultureInfo.InvariantCulture,
            $"rpt.{s.ViewName} ({s.State}, revision {s.PublishedRevision})")));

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

    private static string Views(IEnumerable<DatasetViewState> states) => Listed(states.Select(s => $"rpt.{s.ViewName}"));

    /// <summary>The first names; "…" at the end says that there are more.</summary>
    private static string Listed(IEnumerable<string> names)
    {
        var all = names.ToList();
        return string.Join(", ", all.Take(MaxListed)) + (all.Count > MaxListed ? ", …" : string.Empty);
    }

    private Task<string> Unreadable(CancellationToken ct)
        => Text(
            "health.reportdatasets.unknown", "The state of report dataset views could not be read. See the application log.", null, ct);

    private Task<string> Text(
        string key, string fallback, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct)
        => HealthCatalogText.ResolveAsync(catalog, currentUser, key, fallback, parameters, ct);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "ReportDatasetsHealthCheck: стан вʼюх звітних наборів не прочитано (rpt.usp_DatasetViewState). Перевірте, що скрипт 17-rpt-datasets.sql виконано і службі видано EXECUTE.")]
    private static partial void LogStateUnavailable(ILogger logger, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "ReportDatasetsHealthCheck: no answer in time about the views of the report data sets (rpt.usp_DatasetViewState), not known since {Since:O}. Usual while report views are rebuilt. If no build runs, look for an open transaction that has altered a view in rpt, or for a busy server.")]
    private static partial void LogNoAnswerInTime(ILogger logger, DateTimeOffset since);
}
