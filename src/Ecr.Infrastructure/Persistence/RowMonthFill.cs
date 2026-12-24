using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// fx-month-rows-two-numbers: the year tables that hold their months in rows get the month of each top row (<see cref="RowDef.MonthNumber"/>),
/// where <see cref="RowMonthProof"/> proves it, and the layout "one instance per period": in a year sheet such a table is kept once for the
/// year, in its first month (<see cref="MonthColumnRouter.AppliesToTable"/>), and everything that knows such tables knows it too.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Once, for the versions there were at the update (the mark is <see cref="DoneKey"/>): later a person sets the months in a draft, and a
/// month he took away must not come back by itself.
/// </para>
/// <para>
/// ⛔ A table with a value typed into another month than the first is left alone: after the change that month is not read any more, and the
/// value would be lost without a word. Such a table is named in the log and is asked about again at every start.
/// </para>
/// </remarks>
public sealed partial class RowMonthFill(EcrDbContext db, IMetadataCache metadata, IBackgroundJobScheduler jobs, ILogger logger)
{
    /// <summary>Setting: the greatest version id of the update, then the ids of the tables that still wait.</summary>
    public const string DoneKey = "Template.RowMonthsFilled";

    /// <summary>Tests only: another setting, because the test database is shared.</summary>
    internal string Key { get; init; } = DoneKey;

    /// <summary>Tests only: these versions alone.</summary>
    internal IReadOnlyCollection<int>? OnlyVersions { get; init; }

    /// <summary>Queues the job while something is left; a failure does not stop the start.</summary>
    /// <param name="services">Services of the application.</param>
    /// <param name="logger">Log of the start.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task QueueAtStartAsync(IServiceProvider services, ILogger logger, CancellationToken ct)
    {
        try
        {
            await using var scope = services.CreateAsyncScope();
            var state = await StateAsync(scope.ServiceProvider.GetRequiredService<EcrDbContext>(), DoneKey, ct).ConfigureAwait(false);
            if (state is null or { Waiting.Count: > 0 })
            {
                await scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>()
                    .EnqueueCoalescedAsync<IRowMonthFillJob>(IRowMonthFillJob.Target, payload: null, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogStopped(logger, ex.GetType().Name, ex.Message);
        }
    }

    /// <summary>Decides every table that has no months yet.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Tables that got their months.</returns>
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var state = await StateAsync(db, Key, ct).ConfigureAwait(false);
        var upTo = state?.UpTo ?? await db.TemplateVersions.MaxAsync(v => (int?)v.Id, ct).ConfigureAwait(false) ?? 0;
        var waiting = state?.Waiting;
        var only = OnlyVersions?.ToList();
        var tables = await (
                from table in db.TableDefs.AsNoTracking()
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                join version in db.TemplateVersions.AsNoTracking() on sheet.TemplateVersionId equals version.Id
                where version.Layout == TemplateLayout.YearWithMonthColumns && version.Id <= upTo && !table.IsDeleted && !sheet.IsDeleted
                      && (table.LayoutKind == TableLayoutKind.Static || table.LayoutKind == TableLayoutKind.MonthsInRows)
                      && !db.RowDefs.Any(r => r.TableDefId == table.Id && r.MonthNumber != null)
                      && (waiting == null || waiting.Contains(table.Id)) && (only == null || only.Contains(version.Id))
                orderby version.Id, table.Id
                select new { table.Id, Table = table.Code, Sheet = sheet.Code, VersionId = version.Id, version.TemplateId })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var filled = 0;
        var left = new List<int>();
        var templates = new HashSet<int>();
        foreach (var table in tables)
        {
            ct.ThrowIfCancellationRequested();
            var name = $"{table.Sheet}.{table.Table}";
            var rows = await db.RowDefs.Where(r => r.TableDefId == table.Id && !r.IsDeleted).OrderBy(r => r.Id).ToListAsync(ct).ConfigureAwait(false);
            var (months, reason) = RowMonthProof.Prove(rows);

            // Kept once, the table is calculated in the first month: a formula that asks for the opened month would answer for that one.
            if (months is not null
                && await db.FormulaDefs.AnyAsync(f => f.TableDefId == table.Id && !f.IsDeleted && f.Expression.Contains("[Period"), ct).ConfigureAwait(false))
            {
                (months, reason) = (null, "a formula depends on the opened month");
            }

            if (months is null)
            {
                LogUnproven(logger, name, table.VersionId, reason!);
            }
            else if (await TypedOutsideFirstMonthAsync(table.Id, ct).ConfigureAwait(false) is { } month)
            {
                left.Add(table.Id);
                LogTyped(logger, name, table.VersionId, month);
            }
            else
            {
                await SaveAsync(table.VersionId, table.Id, rows, months, ct).ConfigureAwait(false);
                templates.Add(table.TemplateId);
                filled++;
                LogFilled(logger, name, table.VersionId);
            }

            db.ChangeTracker.Clear();
        }

        await SaveStateAsync(upTo, left, ct).ConfigureAwait(false);
        foreach (var template in templates.Order())
        {
            // The report views of the table read the kept number in every month only after they are generated again.
            await jobs.EnqueueCoalescedAsync<IReportViewsJob>(ReportViewsTarget.Of(template), new ReportViewsTask(template), ct).ConfigureAwait(false);
        }

        return filled;
    }

    /// <summary>The months and the revision of the version in one transaction: every process then reads the version again.</summary>
    private async Task SaveAsync(int versionId, int tableDefId, List<RowDef> rows, IReadOnlyDictionary<int, byte> months, CancellationToken ct)
    {
        await db.Database.CreateExecutionStrategy().ExecuteAsync(
            async token =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync(token).ConfigureAwait(false);
                foreach (var row in rows)
                {
                    if (months.TryGetValue(row.Id, out var month))
                    {
                        row.SetMonthNumber(month);
                    }
                }

                await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, token).ConfigureAwait(false);
                await db.TableDefs.Where(t => t.Id == tableDefId)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.LayoutKind, TableLayoutKind.PerPeriodInstance), token)
                    .ConfigureAwait(false);
                await db.TemplateVersions.Where(v => v.Id == versionId)
                    .ExecuteUpdateAsync(s => s.SetProperty(v => v.PresentationRevision, v => v.PresentationRevision + 1), token)
                    .ConfigureAwait(false);
                await transaction.CommitAsync(token).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
        await metadata.InvalidateAsync(versionId, ct).ConfigureAwait(false);
    }

    /// <summary>The first month, other than the first of its year, with a value a person typed; <c>null</c> - none.</summary>
    /// <remarks>Month by month, so that each reading goes to one partition. A copy of the sheet keeps its months apart and does not count.</remarks>
    private async Task<int?> TypedOutsideFirstMonthAsync(int tableDefId, CancellationToken ct)
    {
        var periods = await db.Periods.AsNoTracking().Select(p => p.PeriodKeyValue).Distinct().OrderBy(p => p).ToListAsync(ct).ConfigureAwait(false);
        foreach (var period in periods)
        {
            var typed = await (
                    from instance in db.TableInstances.AsNoTracking()
                    where instance.PeriodKeyValue == period && instance.TableDefId == tableDefId && instance.SheetCopyId == null
                    join document in db.Documents.AsNoTracking() on instance.DocumentId equals document.Id
                    where db.Periods.Any(p => p.ProjectId == document.ProjectId && p.PeriodKeyValue / 100 == period / 100 && p.PeriodKeyValue < period)
                    join row in db.TableRows.AsNoTracking() on new { Period = instance.PeriodKeyValue, Instance = instance.Id }
                        equals new { Period = row.PeriodKeyValue, Instance = row.TableInstanceId }
                    where !row.IsDeleted
                    join cell in db.CellValues.AsNoTracking() on new { Period = row.PeriodKeyValue, Row = row.Id }
                        equals new { Period = cell.PeriodKeyValue, Row = cell.TableRowId }
                    where !cell.IsCalculated && !cell.IsEmpty
                    select cell.TableRowId)
                .AnyAsync(ct)
                .ConfigureAwait(false);
            if (typed)
            {
                return period;
            }
        }

        return null;
    }

    private static async Task<State?> StateAsync(EcrDbContext db, string key, CancellationToken ct)
    {
        var text = await db.Database
            .SqlQuery<string>($"SELECT s.Value AS Value FROM sys_ecr.SystemSetting AS s WHERE s.[Key] = {key}")
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        var parts = (text ?? string.Empty).Split(';');
        return int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var upTo)
            ? new State(upTo, [.. parts.Skip(1).Where(p => p.Length > 0).Select(p => int.Parse(p, NumberStyles.None, CultureInfo.InvariantCulture))])
            : null;
    }

    private Task<int> SaveStateAsync(int upTo, List<int> waiting, CancellationToken ct)
    {
        var value = string.Join(';', waiting.Prepend(upTo).Select(i => i.ToString(CultureInfo.InvariantCulture)));
        const string description = "Months of the rows of year tables: greatest version id of the update; ids of tables that still wait";
        return db.Database.ExecuteSqlAsync(
            $"""
            UPDATE sys_ecr.SystemSetting WITH (UPDLOCK, HOLDLOCK)
               SET Value = {value}, ModifiedAt = SYSUTCDATETIME(), ModifiedByUserId = NULL
             WHERE [Key] = {Key};
            IF @@ROWCOUNT = 0
                INSERT INTO sys_ecr.SystemSetting ([Key], Value, Description, ModifiedAt, ModifiedByUserId)
                VALUES ({Key}, {value}, {description}, SYSUTCDATETIME(), NULL);
            """,
            ct);
    }

    private sealed record State(int UpTo, List<int> Waiting);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Table {Table} of template version {VersionId} holds its months in rows: they are recorded, and the table is kept once for the year.")]
    private static partial void LogFilled(ILogger logger, string table, int versionId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Table {Table} of template version {VersionId} stays a separate copy in every month: {Reason}. If its rows are months, set the "
                  + "month of the rows in a new version of the template.")]
    private static partial void LogUnproven(ILogger logger, string table, int versionId, string reason);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Table {Table} of template version {VersionId} holds its months in rows, but a value was typed into {Month}, which is not the first "
                  + "month of its year: nothing is changed, or the value would not be seen any more. Every start tries again.")]
    private static partial void LogTyped(ILogger logger, string table, int versionId, int month);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Months of the rows of year tables: not queued ({Type}: {Error}); the next start tries again.")]
    private static partial void LogStopped(ILogger logger, string type, string error);
}
