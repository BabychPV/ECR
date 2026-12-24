using System.Globalization;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Infrastructure.Jobs;
using Microsoft.Data.SqlClient;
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
/// ⛔ After the change every month shows what the first month of the year keeps. So a table is left alone where a value could be lost or an
/// approved month could show other numbers (<see cref="RowMonthFillDoubts"/>). Such a table is named in the log and is asked about again at
/// every start.
/// </para>
/// <para>
/// ⛔ It runs in the start itself, before the first request and the first job: whoever has read the old layout would save a value into a month
/// that is not read any more, however well the change is locked.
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

    /// <summary>
    /// How long one start may take over it. The rest of the tables stay as they are, which is how they were before the update, and the next start
    /// goes on with them: the script that updates an installation waits a minute for the application to answer.
    /// </summary>
    internal TimeSpan Budget { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The step of the start, the same in the application and in the worker: whichever comes first does it, the other one waits for it. So none of
    /// them has read a version yet when its layout changes. A failure does not stop the start, and the next one tries again.
    /// </summary>
    /// <param name="services">Services of the application.</param>
    /// <param name="logger">Log of the start.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="again">Ask again about the tables left last time; the worker starts its processes too often for that.</param>
    public static async Task RunAtStartAsync(IServiceProvider services, ILogger logger, CancellationToken ct, bool again = true)
    {
        try
        {
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();
            if (await StateAsync(db, DoneKey, ct).ConfigureAwait(false) is { } state && (!again || state.Waiting.Count == 0))
            {
                return;
            }

            var fill = new RowMonthFill(
                db, scope.ServiceProvider.GetRequiredService<IMetadataCache>(),
                scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>(), logger);
            await fill.RunAloneAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogStopped(logger, ex.GetType().Name, ex.Message);
        }
    }

    /// <summary>Runs, unless another process does it right now: then waits until that one is ready.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Tables that got their months; <c>null</c> - another process has decided them.</returns>
    internal async Task<int?> RunAloneAsync(CancellationToken ct)
    {
        var connection = db.Database.GetConnectionString()!;
        var resource = "ecr:row-month-fill:" + Key;
        await using (var own = await SqlDistributedLock.TryAcquireAsync(connection, resource, ct).ConfigureAwait(false))
        {
            if (own is not null)
            {
                return await RunAsync(ct).ConfigureAwait(false);
            }
        }

        // The lock goes with the connection of its owner: a process that was killed doesn't hold it.
        await using var after = await SqlDistributedLock.AcquireAsync(connection, resource, Budget + TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        if (after is null)
        {
            LogStopped(logger, nameof(TimeoutException), "another process is still at it");
        }

        return null;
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
        if (waiting is not null)
        {
            // Those the last start did not come to are the first ones: a table that takes too long doesn't keep the others waiting for ever.
            tables = [.. tables.OrderBy(t => waiting.IndexOf(t.Id))];
        }

        var filled = 0;
        var left = new List<int>();
        var templates = new HashSet<int>();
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
            else if ((doubt = await SaveInTimeAsync(table.VersionId, table.Id, rows, months, budget.Token, ct).ConfigureAwait(false)) is not null)
            {
                left.Add(table.Id);
                LogLeft(logger, name, table.VersionId, doubt);
            }
            else
            {
                templates.Add(table.TemplateId);
                filled++;
                LogFilled(logger, name, table.VersionId);
            }

            db.ChangeTracker.Clear();
            if (budget.IsCancellationRequested && i + 1 < tables.Count)
            {
                left.InsertRange(0, tables.Skip(i + 1).Select(t => t.Id));
                LogOutOfTime(logger, tables.Count - i - 1);
                break;
            }
        }

        await SaveStateAsync(upTo, left, ct).ConfigureAwait(false);
        foreach (var template in templates.Order())
        {
            // The report views of the table read the kept number in every month only after they are generated again.
            await jobs.EnqueueCoalescedAsync<IReportViewsJob>(ReportViewsTarget.Of(template), new ReportViewsTask(template), ct).ConfigureAwait(false);
        }

        return filled;
    }

    /// <summary><see cref="SaveAsync"/> within the time of the start: out of time the table stays as it is.</summary>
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
            return "the start has no more time to compare its months";
        }

        if (doubt is null)
        {
            await metadata.InvalidateAsync(versionId, ct).ConfigureAwait(false);
        }

        return doubt;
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
                doubt = await HoldDocumentsAsync(tableDefId, token).ConfigureAwait(false)
                    ? await RowMonthFillDoubts.FindAsync(db, tableDefId, token).ConfigureAwait(false)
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

    /// <summary>
    /// Takes the documents that have the table, or the sheet of it, for this transaction. Every writer of a document and every submission holds
    /// the same lock shared (<see cref="SheetEditGate.StructureResourceOf"/>): what they have begun is finished first.
    /// </summary>
    /// <returns><c>false</c> - somebody did not finish in time.</returns>
    private async Task<bool> HoldDocumentsAsync(int tableDefId, CancellationToken ct)
    {
        var documents = await db.TableInstances.AsNoTracking().Where(i => i.TableDefId == tableDefId).Select(i => i.DocumentId)
            .Union(db.DocumentSheets.AsNoTracking()
                .Where(d => db.TableDefs.Any(t => t.Id == tableDefId && t.SheetDefId == d.SheetDefId)).Select(d => d.DocumentId))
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
        Message = "Table {Table} of template version {VersionId} holds its months in rows, but it stays a separate copy in every month: {Reason}. "
                  + "One table of the year would lose or change what these months show. Every start tries again.")]
    private static partial void LogLeft(ILogger logger, string table, int versionId, string reason);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Months of the rows of year tables: no more time in this start, {Count} tables stay a separate copy in every month until the next one.")]
    private static partial void LogOutOfTime(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Months of the rows of year tables: not decided ({Type}: {Error}); the next start tries again.")]
    private static partial void LogStopped(ILogger logger, string type, string error);
}
