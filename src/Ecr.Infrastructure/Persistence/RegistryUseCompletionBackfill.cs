using System.Globalization;
using Ecr.Application.Calculations.RegistryReads;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// fx-registry-use-complete: records the uses of template and methodology versions that were published before the publication recorded all
/// of them. Runs as a job that the start of the application queues, once per <see cref="CurrentRevision"/> of the rule; the state is
/// <see cref="RegistryUseCompletionState"/>.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ It only adds, and only to a version nobody touched since it was read: the version is read without a lock, then its row is locked for
/// the short write and its uses are compared with what was there before. A publication that came in between wins.
/// </para>
/// <para>
/// Every version is one short transaction with its uses and the state together: a stopped start goes on from the same place. A version
/// that failed stays in the state and is tried again by the next starts, <see cref="MaxTries"/> times in one build of the application, then
/// it is given up (<c>RegistryUseCompletionBackfill.GiveUp.cs</c>); until it is read a change of a registry it only reaches does not mark its months.
/// </para>
/// <para>
/// ⛔ It queues nothing and changes no number. The uses of methodologies are written with a mark (<see cref="RegistryReadReasons.Mark"/>),
/// also those a formula names: a named one would change the composition of calculation subjects.
/// </para>
/// </remarks>
public sealed partial class RegistryUseCompletionBackfill(
    EcrDbContext db, PublishedRegistryUseReader reader, IRegistryUseStore store, ILogger? logger = null)
{
    /// <summary>⛔ Raise it when the rule finds more registries than before: every published version is read once more.</summary>
    internal const int CurrentRevision = 2;

    /// <summary>How many version ids are read at once.</summary>
    private const int PageSize = 200;

    /// <summary>Limit of versions per start; the next start goes on.</summary>
    private const int MaxVersions = 5_000;

    /// <summary>How many of the failed versions of each kind one start tries again.</summary>
    internal const int MaxRetries = 50;

    /// <summary>How long the write waits for a publication of the same version before it gives up until the next start.</summary>
    private const string LimitLockWait = "SET LOCK_TIMEOUT 3000;";

    /// <summary>Tests only: a state of their own in the shared database.</summary>
    internal string StateKey { get; init; } = RegistryUseCompletionState.Key;

    /// <summary>Tests only: another revision of the rule.</summary>
    internal int Revision { get; init; } = CurrentRevision;

    /// <summary>Tests only: these template versions.</summary>
    internal IReadOnlyCollection<int>? OnlyTemplates { get; init; }

    /// <summary>Tests only: these methodology versions.</summary>
    internal IReadOnlyCollection<int>? OnlyMethodologies { get; init; }

    /// <summary>Tests only: runs after a version is read and before it is written.</summary>
    internal Func<Task>? AfterRead { get; init; }

    /// <summary>Name of the lock: one instance does the work, another one that starts at the same time skips it.</summary>
    internal string LockResource => "ecr:" + StateKey;

    /// <summary>Told after every version how much is done, in percent (0-99).</summary>
    internal Func<int, CancellationToken, Task>? Report { get; init; }

    /// <summary>
    /// The step of the start: one read of the state, and the work goes to a job (<see cref="IRegistryUseCompletionJob"/>) if something is left:
    /// on 210 versions it takes more than 40 seconds, and nobody has to wait for it. ⛔ No failure stops the start.
    /// </summary>
    /// <param name="services">Root services.</param>
    /// <param name="logger">Log of the start.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Whether a job was queued.</returns>
    public static async Task<bool> QueueAtStartAsync(IServiceProvider services, ILogger logger, CancellationToken ct)
    {
        try
        {
            await using var scope = services.CreateAsyncScope();
            var state = await RegistryUseCompletionState
                .ReadAsync(scope.ServiceProvider.GetRequiredService<EcrDbContext>(), RegistryUseCompletionState.Key, ct).ConfigureAwait(false);
            if (!HasWork(state, CurrentRevision))
            {
                if (state is { } known && GivenUpNames(known) is { Count: > 0 } names)
                {
                    LogGivenUp(logger, names.Count, MaxTries, Names(names), RegistryUseCompletionState.Key);
                }

                return false;
            }

            await scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>()
                .EnqueueCoalescedAsync<IRegistryUseCompletionJob>(IRegistryUseCompletionJob.Target, payload: null, ct).ConfigureAwait(false);
            LogQueued(logger);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogStopped(logger, ex.GetType().Name, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Something is left: a new revision, versions not read yet, versions that failed, or versions another build gave up.
    /// </summary>
    internal static bool HasWork(RegistryUseCompletionState? state, int revision, string? build = null)
        => state is not { Done: true } || state.Revision != revision
           || state.Templates.Failed.Count + state.Methodologies.Failed.Count + state.Libraries.Failed.Count > 0
           || (state.Unread > 0 && !string.Equals(state.Build, build ?? CurrentBuild, StringComparison.Ordinal));

    /// <summary>Does what is left of the current revision.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>How many uses were added.</returns>
    /// <remarks>A failure of the whole work is thrown: the job ends as failed, and the state keeps the place to go on from.</remarks>
    public async Task<int> RunAsync(CancellationToken ct)
    {
        try
        {
            await using var single = await SqlDistributedLock
                .TryAcquireAsync(
                    db.Database.GetConnectionString() ?? throw new InvalidOperationException("The context has no connection string."),
                    LockResource, ct)
                .ConfigureAwait(false);
            if (single is null)
            {
                Log(static l => LogElsewhere(l));
                return 0;
            }

            return await RunCoreAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            db.ChangeTracker.Clear();
            Log(l => LogStopped(l, ex.GetType().Name, ex.Message));
            throw;
        }
    }

    private async Task<int> RunCoreAsync(CancellationToken ct)
    {
        var state = await RegistryUseCompletionState.ReadAsync(db, StateKey, ct).ConfigureAwait(false);
        if (state?.Revision != Revision)
        {
            state = new RegistryUseCompletionState { Revision = Revision };
        }

        state.StartBuild(Build);
        var wasDone = state.Done;
        var run = new Progress { Total = Report is null || wasDone ? 0 : await CountAsync(state, ct).ConfigureAwait(false) };
        RegistryUseCompletionPart[] parts = [state.Templates, state.Methodologies, state.Libraries];
        foreach (var part in parts)
        {
            foreach (var id in part.Failed.Take(MaxRetries).ToList())
            {
                await OneAsync(state, part, id, run, ct).ConfigureAwait(false);
            }
        }

        if (!wasDone)
        {
            // Libraries last: a library that reads an entry of its caller needs what the caller itself reads.
            foreach (var part in parts)
            {
                List<int> page;
                while (run.Versions < MaxVersions && (page = await NextAsync(state, part, ct).ConfigureAwait(false)).Count > 0)
                {
                    foreach (var id in page)
                    {
                        await OneAsync(state, part, id, run, ct).ConfigureAwait(false);
                    }
                }
            }

            if (run.Versions < MaxVersions)
            {
                state.Done = true;
                await state.SaveAsync(db, StateKey, ct).ConfigureAwait(false);
            }
        }

        var failed = parts.Sum(p => p.Failed.Count);
        if (run.Versions > 0 || failed > 0)
        {
            Log(l => LogFinished(l, run.Uses, run.Versions, state.Done, failed));
        }

        if (failed > 0)
        {
            Log(l => LogFailed(l, Ids(state.Templates), Ids([.. state.Methodologies.Failed, .. state.Libraries.Failed]), MaxTries));
        }

        if (GivenUpNames(state) is { Count: > 0 } names)
        {
            Log(l => LogGivenUp(l, names.Count, MaxTries, Names(names), StateKey));
        }

        return run.Uses;
    }

    private static string Ids(RegistryUseCompletionPart part) => Ids(part.Failed);

    private static string Ids(List<int> ids)
        => ids.Count == 0
            ? "-"
            : string.Join(", ", ids.Take(MaxRetries).Select(i => i.ToString(CultureInfo.InvariantCulture)))
              + (ids.Count > MaxRetries ? ", ..." : string.Empty);

    private async Task<List<int>> NextAsync(RegistryUseCompletionState state, RegistryUseCompletionPart part, CancellationToken ct)
    {
        var after = part.LastId;
        if (ReferenceEquals(part, state.Templates))
        {
            var templates = db.TemplateVersions.AsNoTracking()
                .Where(v => v.Id > after && (v.Status == TemplateVersionStatus.Published || v.Status == TemplateVersionStatus.Deprecated));
            if (OnlyTemplates is { } only)
            {
                templates = templates.Where(v => only.Contains(v.Id));
            }

            return await templates.OrderBy(v => v.Id).Select(v => v.Id).Take(PageSize).ToListAsync(ct).ConfigureAwait(false);
        }

        var libraries = ReferenceEquals(part, state.Libraries);
        var versions = db.MethodologyVersions.AsNoTracking()
            .Where(v => v.Id > after && (v.Status == TemplateVersionStatus.Published || v.Status == TemplateVersionStatus.Deprecated)
                        && db.Methodologies.Any(m => m.Id == v.MethodologyId && (m.Kind == MethodologyKind.Library) == libraries));
        if (OnlyMethodologies is { } these)
        {
            versions = versions.Where(v => these.Contains(v.Id));
        }

        return await versions.OrderBy(v => v.Id).Select(v => v.Id).Take(PageSize).ToListAsync(ct).ConfigureAwait(false);
    }

    /// <summary>How many versions are left: only for the progress.</summary>
    private async Task<int> CountAsync(RegistryUseCompletionState state, CancellationToken ct)
    {
        var (templates, methodologies, libraries) = (state.Templates.LastId, state.Methodologies.LastId, state.Libraries.LastId);
        return await db.TemplateVersions.CountAsync(
                   v => v.Id > templates && (v.Status == TemplateVersionStatus.Published || v.Status == TemplateVersionStatus.Deprecated), ct)
                   .ConfigureAwait(false)
               + await db.MethodologyVersions.CountAsync(
                   v => (v.Status == TemplateVersionStatus.Published || v.Status == TemplateVersionStatus.Deprecated)
                        && v.Id > (db.Methodologies.Any(m => m.Id == v.MethodologyId && m.Kind == MethodologyKind.Library) ? libraries : methodologies),
                   ct).ConfigureAwait(false);
    }

    /// <summary>One version. Its failure is kept in the state; only a failure to save the state stops the work.</summary>
    private async Task OneAsync(
        RegistryUseCompletionState state, RegistryUseCompletionPart part, int id, Progress run, CancellationToken ct, bool keepPlace = false)
    {
        if (Report is { } report && run.Total > 0)
        {
            await report(Math.Min(99, run.Versions * 100 / run.Total), ct).ConfigureAwait(false);
        }

        run.Versions++;
        part.LastId = keepPlace ? part.LastId : Math.Max(part.LastId, id);
        part.Failed.Remove(id);
        part.GivenUp.Remove(id);
        var tries = part.Tries.GetValueOrDefault(id) + 1;
        part.Tries.Remove(id);
        try
        {
            run.Uses += ReferenceEquals(part, state.Templates)
                ? await TemplateAsync(state, id, ct).ConfigureAwait(false)
                : await MethodologyAsync(state, id, ReferenceEquals(part, state.Libraries), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log(l => LogVersionFailed(l, ReferenceEquals(part, state.Templates) ? "template" : "methodology", id, ex.GetType().Name, ex.Message));
            db.ChangeTracker.Clear();

            part.Tries[id] = tries;
            if (tries >= MaxTries)
            {
                part.GivenUp[id] = await DescribeAsync(ReferenceEquals(part, state.Templates), id, ex, ct).ConfigureAwait(false);
            }
            else
            {
                // To the end: the next start tries the others first if there are more than it may try.
                part.Failed.Add(id);
            }

            await state.SaveAsync(db, StateKey, ct).ConfigureAwait(false);
        }
    }

    private async Task<int> TemplateAsync(RegistryUseCompletionState state, int id, CancellationToken ct)
    {
        var before = await TemplateMarkAsync(id, ct).ConfigureAwait(false);
        var (uses, unreadable) = before is null ? ([], []) : await reader.OfTemplateAsync(id, ct).ConfigureAwait(false);
        if (unreadable.Count > 0)
        {
            Log(l => LogUnreadable(
                l, id, unreadable.Count, string.Join("; ", unreadable.Take(MaxRetries)) + (unreadable.Count > MaxRetries ? "; ..." : string.Empty)));
        }

        return await WriteAsync(
                state, before,
                token => TemplateMarkAsync(id, token),
                token => db.Database.ExecuteSqlAsync(
                    $"DECLARE @id int; SELECT @id = Id FROM cfg.TemplateVersion WITH (UPDLOCK, ROWLOCK) WHERE Id = {id};", token),
                async token =>
                {
                    var formulas = uses.Select(u => u.SourceId).Distinct().ToList();
                    var known = (await db.RegistryUses.AsNoTracking()
                            .Where(u => u.SourceKind == RegistryUse.TemplateFormulaSource && formulas.Contains(u.SourceId))
                            .Select(u => new { u.SourceId, u.RegistryDefId, u.FieldPath })
                            .ToListAsync(token)
                            .ConfigureAwait(false))
                        .Select(u => (u.SourceId, u.RegistryDefId, u.FieldPath))
                        .ToHashSet();
                    db.RegistryUses.AddRange(uses
                        .Where(u => known.Add((u.SourceId, u.RegistryDefId, u.FieldPath)))
                        .Select(u => RegistryUse.ForTemplateFormula(u.SourceId, u.RegistryDefId, u.FieldPath)));
                },
                ct)
            .ConfigureAwait(false);
    }

    private async Task<int> MethodologyAsync(RegistryUseCompletionState state, int id, bool library, CancellationToken ct)
    {
        var before = await MethodologyMarkAsync(id, ct).ConfigureAwait(false);
        var read = before is null ? MethodologyRegistryUseSet.Empty : await reader.OfMethodologyAsync(id, ct).ConfigureAwait(false);
        return await WriteAsync(
                state, before,
                token => MethodologyMarkAsync(id, token),
                token => db.Database.ExecuteSqlAsync(
                    $"DECLARE @id int; SELECT @id = Id FROM calc.MethodologyVersion WITH (UPDLOCK, ROWLOCK) WHERE Id = {id};", token),
                async token =>
                {
                    // The substances and the row filter have a life of their own: a registry known only by them gets its own record.
                    var known = (await db.RegistryUses.AsNoTracking()
                            .Where(u => u.SourceKind == RegistryUse.MethodologyVersionSource && u.SourceId == id
                                        && (u.FormulaCode == null
                                            || (u.FormulaCode != MethodologyImplicitRegistryUses.Substances
                                                && u.FormulaCode != MethodologyImplicitRegistryUses.RowFilter)))
                            .Select(u => u.RegistryDefId)
                            .Distinct()
                            .ToListAsync(token)
                            .ConfigureAwait(false))
                        .ToHashSet();
                    db.RegistryUses.AddRange(read.Uses
                        .Where(u => known.Add(u.RegistryDefId))
                        .Select(u => RegistryUse.ForMethodologyFormula(
                            id,
                            u.FormulaCode!.StartsWith(RegistryReadReasons.Mark, StringComparison.Ordinal)
                                ? u.FormulaCode
                                : RegistryReadReasons.NamedEarlier,
                            u.RegistryDefId, fieldPath: null)));

                    // Formulas of any methodology can be imported; a script only from a library (the run compiles an import as one).
                    var version = await db.MethodologyVersions.Where(v => v.Id == id).Select(v => new { v.MethodologyId, v.Engine })
                        .SingleAsync(token).ConfigureAwait(false);
                    if (library || version.Engine == MethodologyEngine.Formulas)
                    {
                        await store.AddImporterUsesAsync(
                                version.MethodologyId, [.. read.Uses.Select(u => u.RegistryDefId).Distinct()], read.ReadsCallerEntries, token)
                            .ConfigureAwait(false);
                    }
                },
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>The short write: the row of the version is locked, its uses are still those that were read, the state goes with them.</summary>
    /// <returns>How many uses were added.</returns>
    private async Task<int> WriteAsync(
        RegistryUseCompletionState state,
        string? before,
        Func<CancellationToken, Task<string?>> mark,
        Func<CancellationToken, Task> lockVersion,
        Func<CancellationToken, Task> stage,
        CancellationToken ct)
    {
        if (AfterRead is { } hook)
        {
            await hook().ConfigureAwait(false);
        }

        return await db.Database.CreateExecutionStrategy().ExecuteAsync(
            async token =>
            {
                db.ChangeTracker.Clear();
                await using var transaction = await db.Database.BeginTransactionAsync(token).ConfigureAwait(false);

                // For this connection only until it returns to the pool: its reset restores the default.
                await db.Database.ExecuteSqlRawAsync(LimitLockWait, token).ConfigureAwait(false);
                await lockVersion(token).ConfigureAwait(false);

                // ⛔ A separate statement after the lock: one statement would see the uses as they were before it waited.
                if (before is not null && await mark(token).ConfigureAwait(false) == before)
                {
                    await stage(token).ConfigureAwait(false);
                }

                var added = db.ChangeTracker.Entries<RegistryUse>().Count(e => e.State == EntityState.Added);
                await db.SaveChangesAsync(token).ConfigureAwait(false);
                await state.SaveAsync(db, StateKey, token).ConfigureAwait(false);
                await transaction.CommitAsync(token).ConfigureAwait(false);
                db.ChangeTracker.Clear();
                return added;
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>What a publication of the version changes; <c>null</c> - there is no version.</summary>
    private async Task<string?> TemplateMarkAsync(int id, CancellationToken ct)
        => await db.Database
            .SqlQuery<string>($"""
                SELECT CONCAT(v.Status, N'|', (SELECT CONCAT(COUNT(*), N'/', MAX(u.Id))
                                                 FROM cfg.SheetDef AS s
                                                 JOIN cfg.TableDef AS t ON t.SheetDefId = s.Id
                                                 JOIN cfg.FormulaDef AS f ON f.TableDefId = t.Id
                                                 JOIN cfg.RegistryUse AS u ON u.SourceKind = 0 AND u.SourceId = f.Id
                                                WHERE s.TemplateVersionId = v.Id)) AS Value
                  FROM cfg.TemplateVersion AS v
                 WHERE v.Id = {id}
                """)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    private async Task<string?> MethodologyMarkAsync(int id, CancellationToken ct)
        => await db.Database
            .SqlQuery<string>($"""
                SELECT CONCAT(v.Status, N'|', v.Engine, N'|', CONVERT(nvarchar(64), v.ScriptHash, 2), N'|',
                              (SELECT CONCAT(COUNT(*), N'/', MAX(u.Id))
                                 FROM cfg.RegistryUse AS u
                                WHERE u.SourceKind = 1 AND u.SourceId = v.Id)) AS Value
                  FROM calc.MethodologyVersion AS v
                 WHERE v.Id = {id}
                """)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    private void Log(Action<ILogger> write)
    {
        if (logger is not null)
        {
            write(logger);
        }
    }

    private sealed class Progress
    {
        public int Total { get; init; }

        public int Versions { get; set; }

        public int Uses { get; set; }
    }
}
