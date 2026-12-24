using System.Reflection;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Infrastructure.Jobs;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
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
/// ⛔ After the change every month shows what the first month of the year keeps. So a table is left alone where a value could be lost or any
/// month, open or approved, would show other numbers (<see cref="RowMonthFillDoubts"/>). Such a table is named in the log and is asked about again at
/// the next update.
/// </para>
/// <para>
/// ⛔ It runs in the start itself, before the first request and the first job: whoever has read the old layout would save a value into a month
/// that is not read any more, however well the change is locked.
/// </para>
/// </remarks>
public sealed partial class RowMonthFill(EcrDbContext db, IMetadataCache metadata, IBackgroundJobScheduler jobs, ILogger logger)
{
    /// <summary>Setting: what the last run left (<see cref="State"/>).</summary>
    public const string DoneKey = "Template.RowMonthsFilled";

    /// <summary>Tests only: another setting, because the test database is shared.</summary>
    internal string Key { get; init; } = DoneKey;

    /// <summary>Tests only: these versions alone.</summary>
    internal IReadOnlyCollection<int>? OnlyVersions { get; init; }

    /// <summary>
    /// How long one start may take over it. The rest of the tables stay as they are, which is how they were before the update, and the next update
    /// goes on with them: the script that updates an installation waits a minute for the application to answer.
    /// </summary>
    internal TimeSpan Budget { get; init; } = TimeSpan.FromSeconds(RowMonthFillDoubts.DefaultCompareSeconds + 5);

    /// <summary>The most seconds one table is compared (<see cref="RowMonthFillDoubts.CompareSecondsKey"/>).</summary>
    internal int CompareSeconds { get; init; } = RowMonthFillDoubts.DefaultCompareSeconds;

    /// <summary>The build that decides; tests give another one.</summary>
    internal string Build { get; init; } =
        typeof(RowMonthFill).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? string.Empty;

    /// <summary>
    /// The step of the start, the same in the application and in the worker, before the first request and the first job. An error does not stop
    /// the start: the old layout reads as before.
    /// </summary>
    /// <param name="services">Services of the application.</param>
    /// <param name="logger">Log of the start.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task RunAtStartAsync(IServiceProvider services, ILogger logger, CancellationToken ct)
    {
        try
        {
            await using var scope = services.CreateAsyncScope();
            var seconds = RowMonthFillDoubts.ReadCompareSeconds(scope.ServiceProvider.GetService<IConfiguration>());
            var fill = new RowMonthFill(
                scope.ServiceProvider.GetRequiredService<EcrDbContext>(), scope.ServiceProvider.GetRequiredService<IMetadataCache>(),
                scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>(), logger)
            {
                CompareSeconds = seconds,
                Budget = TimeSpan.FromSeconds(seconds + 5),
            };
            await fill.RunOnceAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogStopped(logger, ex.GetType().Name, ex.Message);
        }
    }

    /// <summary>
    /// Once per build. ⛔ An update stops every process, so when the first one of a new build comes here, none has read a layout yet, and the
    /// others wait at the lock. A start of ONE process later must not change a layout: another one is running and may still write by the old one.
    /// So the build is recorded before the work: whatever this start does not finish waits for the next update.
    /// </summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Tables that got their months; <c>null</c> - this build has had its turn, or there is nothing left.</returns>
    internal async Task<int?> RunOnceAsync(CancellationToken ct)
    {
        if (await StateAsync(ct).ConfigureAwait(false) is { Waiting.Count: 0 })
        {
            return null;
        }

        // The lock goes with the connection of its owner: a process that was killed doesn't hold it.
        await using var own = await SqlDistributedLock
            .AcquireAsync(db.Database.GetConnectionString()!, LockName, Budget + TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        if (own is null)
        {
            LogStopped(logger, nameof(TimeoutException), "another process is still at it");
            return null;
        }

        var state = await StateAsync(ct).ConfigureAwait(false);
        if (state is { Waiting.Count: 0 } || string.Equals(state?.Build, Build, StringComparison.Ordinal))
        {
            return null;
        }

        await SaveStateAsync(new State(await UpToAsync(state, ct).ConfigureAwait(false), Build, state?.Waiting), ct).ConfigureAwait(false);
        return await RunAsync(ct).ConfigureAwait(false);
    }

    internal string LockName => "ecr:row-month-fill:" + Key;

    private async Task<int> UpToAsync(State? state, CancellationToken ct)
        => state?.UpTo ?? await db.TemplateVersions.MaxAsync(v => (int?)v.Id, ct).ConfigureAwait(false) ?? 0;

    /// <summary>Decides every table that has no months yet.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Tables that got their months.</returns>
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var state = await StateAsync(ct).ConfigureAwait(false);
        var upTo = await UpToAsync(state, ct).ConfigureAwait(false);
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
        if (waiting is not null)
        {
            // Those the last update did not come to are the first ones: a table that takes too long doesn't keep the others waiting for ever.
            tables = [.. tables.OrderBy(t => waiting.IndexOf(t.Id))];
        }

        var filled = 0;
        var left = new List<int>();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (Budget > TimeSpan.Zero)
        {
            budget.CancelAfter(Budget);
        }
        else
        {
            await budget.CancelAsync().ConfigureAwait(false);
        }

        for (var i = 0; i < tables.Count; i++)
        {
            var table = tables[i];
            var name = $"{table.Sheet}.{table.Table}";
            string? doubt;
            var rows = await db.RowDefs.Where(r => r.TableDefId == table.Id && !r.IsDeleted).OrderBy(r => r.Id).ToListAsync(ct).ConfigureAwait(false);
            var (months, reason) = RowMonthProof.Prove(rows);

            if (months is null)
            {
                LogUnproven(logger, name, table.VersionId, reason!);
            }
            else if ((doubt = await SaveInTimeAsync(table.VersionId, table.Id, rows, months, budget.Token, ct).ConfigureAwait(false)) is not null)
            {
                left.Add(table.Id);
                LogLeft(logger, name, table.VersionId, doubt);
            }
            else
            {
                filled++;
                LogFilled(logger, name, table.VersionId);

                // The report views of the table read the kept number in every month only after they are generated again.
                db.ChangeTracker.Clear();
                await jobs.EnqueueCoalescedAsync<IReportViewsJob>(
                    ReportViewsTarget.Of(table.TemplateId), new ReportViewsTask(table.TemplateId), ct).ConfigureAwait(false);
            }

            db.ChangeTracker.Clear();
            if (budget.IsCancellationRequested && i + 1 < tables.Count)
            {
                left.InsertRange(0, tables.Skip(i + 1).Select(t => t.Id));
                LogOutOfTime(logger, tables.Count - i - 1);
                break;
            }
        }

        await SaveStateAsync(new State(upTo, Build, left), ct).ConfigureAwait(false);
        return filled;
    }

    /// <summary>Decides and saves in one transaction, with the documents of the table held: nobody types or approves in between.</summary>
    /// <returns>Why the table is left as it is; <c>null</c> - it got its months.</returns>
    /// <remarks>The revision of the version goes with the months: every process then reads the version again.</remarks>
    private async Task<string?> SaveAsync(int versionId, int tableDefId, List<RowDef> rows, IReadOnlyDictionary<int, byte> months, CancellationToken ct)
    {
        string? doubt = null;
        await db.Database.CreateExecutionStrategy().ExecuteAsync(
            async token =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync(token).ConfigureAwait(false);
                doubt = await HoldDocumentsAsync(versionId, token).ConfigureAwait(false)
                    ? (await RowMonthFillDoubts.FindAsync(db, tableDefId, CompareSeconds, token).ConfigureAwait(false))?.Reason
                    : "its documents are being changed right now";
                if (doubt is not null)
                {
                    return;
                }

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
        return doubt;
    }

    /// <summary><see cref="SaveAsync"/> within the time of the start: out of time the table stays as it is.</summary>
    /// <remarks>The cache is cleared after the commit; cleared before, a reader in between would fill it with the old layout.</remarks>
    private async Task<string?> SaveInTimeAsync(
        int versionId, int tableDefId, List<RowDef> rows, IReadOnlyDictionary<int, byte> months, CancellationToken budget, CancellationToken ct)
    {
        string? doubt;
        try
        {
            doubt = await SaveAsync(versionId, tableDefId, rows, months, budget).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or SqlException && budget.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // The time may have ended while the server was committing: whoever read the version meanwhile reads it again.
            await metadata.InvalidateAsync(versionId, ct).ConfigureAwait(false);
            return "the start has no more time to compare its months";
        }

        if (doubt is null)
        {
            await metadata.InvalidateAsync(versionId, ct).ConfigureAwait(false);
        }

        return doubt;
    }

    /// <summary>
    /// Takes the documents of the template for this transaction, those of its other versions too: which of them have the table is not worth a
    /// reading of all copies. Every writer of a document and every submission holds
    /// the same lock shared (<see cref="SheetEditGate.StructureResourceOf"/>): what they have begun is finished first.
    /// </summary>
    /// <returns><c>false</c> - somebody did not finish in time.</returns>
    private async Task<bool> HoldDocumentsAsync(int versionId, CancellationToken ct)
    {
        var templateId = await db.TemplateVersions.Where(v => v.Id == versionId).Select(v => v.TemplateId).SingleAsync(ct).ConfigureAwait(false);
        var documents = await db.Documents.AsNoTracking()
            .Where(d => d.TemplateId == templateId
                        || (d.TemplateId == null && db.Projects.Any(p => p.Id == d.ProjectId && db.TemplateVersions.Any(
                            v => v.Id == p.TemplateVersionId && v.TemplateId == templateId))))
            .Select(d => d.Id)
            .OrderBy(d => d)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var resources = JsonSerializer.Serialize(documents.Select(SheetEditGate.StructureResourceOf));
        var codes = await db.Database
            .SqlQuery<int>(
                $"""
                 DECLARE @code int = 0, @resource nvarchar(255);
                 DECLARE documents CURSOR LOCAL FAST_FORWARD FOR
                     SELECT CONVERT(nvarchar(255), j.value) FROM OPENJSON({resources}) AS j ORDER BY CONVERT(int, j.[key]);
                 OPEN documents;
                 FETCH NEXT FROM documents INTO @resource;
                 WHILE @@FETCH_STATUS = 0 AND @code >= 0
                 BEGIN
                     EXEC @code = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 5000;
                     FETCH NEXT FROM documents INTO @resource;
                 END
                 CLOSE documents;
                 DEALLOCATE documents;
                 SELECT @code AS Value;
                 """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return codes.Single() >= 0;
    }

    private async Task<State?> StateAsync(CancellationToken ct)
    {
        var text = await db.Database
            .SqlQuery<string>($"SELECT s.Value AS Value FROM sys_ecr.SystemSetting AS s WHERE s.[Key] = {Key}")
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        return text is null ? null : JsonSerializer.Deserialize<State>(text);
    }

    private Task<int> SaveStateAsync(State state, CancellationToken ct)
    {
        var value = JsonSerializer.Serialize(state);
        const string description =
            "Months of the rows of year tables: greatest version id of the update, the build that tried last, ids of the tables that still wait";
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

    /// <param name="UpTo">Greatest version id at the update.</param>
    /// <param name="Build">The build that tried last.</param>
    /// <param name="Waiting">Tables that still wait; <c>null</c> - none is decided.</param>
    private sealed record State(int UpTo, string Build, List<int>? Waiting);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Table {Table} of template version {VersionId} holds its months in rows: they are recorded, and the table is kept once for the year.")]
    private static partial void LogFilled(ILogger logger, string table, int versionId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Table {Table} of template version {VersionId} stays a separate copy in every month: {Reason}. If its rows are months, set the "
                  + "month of the rows in a new version of the template.")]
    private static partial void LogUnproven(ILogger logger, string table, int versionId, string reason);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Table {Table} of template version {VersionId} holds its months in rows, but it stays a separate copy in every month: {Reason}. "
                  + "One table of the year would lose or change what these months show. The next update tries again.")]
    private static partial void LogLeft(ILogger logger, string table, int versionId, string reason);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Months of the rows of year tables: no more time in this start, {Count} tables stay a separate copy in every month until the next update.")]
    private static partial void LogOutOfTime(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Months of the rows of year tables: not decided ({Type}: {Error}); the next update tries again.")]
    private static partial void LogStopped(ILogger logger, string type, string error);
}
