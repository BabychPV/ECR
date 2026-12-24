// src/Ecr.Infrastructure/Jobs/RegistryMonthMarks.cs
using System.Runtime.CompilerServices;
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// fx-registry-change-month-without-run: the answer "this month, which no run has calculated, is out of date because a registry changed" is
/// decided ONCE, when the registry changes, and stored as an entry of <c>aud.RowChange</c> (origin <c>RegistryChanged</c>, the code of the
/// registry in <c>CorrelationId</c>). The readers only seek it (<see cref="StaleFormulaRegistries.Runless"/>); a run that starts later
/// takes it away, as it takes away any input change.
/// </summary>
/// <remarks>
/// <para>
/// The rule is <see cref="StaleFormulaRegistries.EditOnly"/>, asked for ONE registry and ONE month at a time (the whole month of the project:
/// the cheap shape of that text), in portions of documents, so that a project of thousands of documents does not lock the journal as a whole.
/// One entry per document, month and registry, at the first table that reads it.
/// </para>
/// <para>
/// Idempotent: a document and month that already hold an entry of this registry newer than its change get no second one. An approved month
/// is marked only by a change after its approval, as in the rule. Until the job has run the months look current: the intent waits in
/// <c>itg.RecalcOutbox</c> and the submit gate holds the document meanwhile (<c>SourceCascadePendingGate</c>).
/// </para>
/// </remarks>
public static class RegistryMonthMarks
{
    /// <summary>Documents (by the range of their ids) in one statement.</summary>
    public const int DocumentIdWindow = 2000;

    /// <summary>Without it each statement read all instances of the month: the price was the number of windows times the month.</summary>
    private const string SeekByDocuments = "WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))";

    /// <summary>Writes the entries for one registry.</summary>
    /// <param name="db">Context.</param>
    /// <param name="clock">Clock of the entry.</param>
    /// <param name="registryDefId">The registry that changed.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many entries were written.</returns>
    public static async Task<int> WriteAsync(EcrDbContext db, IClock clock, int registryDefId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(clock);
        OutOfDateMarks.RequireListed(CellChangeOrigins.RegistryChanged);

        var first = await db.Documents.AsNoTracking().MinAsync(d => (long?)d.Id, ct).ConfigureAwait(false);
        var last = await db.Documents.AsNoTracking().MaxAsync(d => (long?)d.Id, ct).ConfigureAwait(false);
        if (first is null || last is null)
        {
            return 0;
        }

        var periods = await db.Periods.AsNoTracking().Select(p => p.PeriodKeyValue).Distinct().OrderBy(k => k).ToListAsync(ct).ConfigureAwait(false);
        var marked = 0;
        foreach (var period in periods)
        {
            for (var from = first.Value; from <= last.Value; from += DocumentIdWindow)
            {
                var to = from + DocumentIdWindow - 1;
                marked += await db.Database
                    .ExecuteSqlAsync(
                        FormattableStringFactory.Create(
                            $$"""
                            INSERT aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey,
                                                  Action, ChangedByUserId, Origin, CorrelationId)
                            SELECT {0}, q.DocumentId, q.PeriodKey, q.TableInstanceId, q.TableDefId, 0, N'', 3, 0, {1}, LEFT(q.Code, 64)
                              FROM (SELECT e.DocumentId, e.PeriodKey, e.TableInstanceId, e.TableDefId, e.Code, e.ChangedAt,
                                           ROW_NUMBER() OVER (PARTITION BY e.DocumentId, e.PeriodKey ORDER BY e.TableInstanceId) AS n
                                      FROM ({{StaleFormulaRegistries.EditOnly("ti.PeriodKey = {3} AND tr0.RegistryDefId = {2} AND ti.DocumentId BETWEEN {4} AND {5}", SeekByDocuments)}}) AS e) AS q
                             WHERE q.n = 1
                               AND NOT EXISTS (SELECT 1 FROM aud.RowChange AS m
                                                WHERE m.DocumentId = q.DocumentId AND m.PeriodKey = q.PeriodKey
                                                  AND m.Origin = {1} AND m.CorrelationId = LEFT(q.Code, 64)
                                                  AND m.TableRowId = 0 AND m.[Action] = 3 AND m.ChangedAt >= q.ChangedAt)
                            OPTION (RECOMPILE)
                            """,
                            clock.UtcNow, CellChangeOrigins.RegistryChanged, registryDefId, period, from, to),
                        ct)
                    .ConfigureAwait(false);
            }
        }

        if (marked > 0)
        {
            StaleCountsEpoch.Find(db)?.Invalidate(db);
        }

        return marked;
    }
}

/// <summary>Handler of <see cref="RecalcIntents.RegistryMonthMark"/>: the entries of <see cref="RegistryMonthMarks"/>.</summary>
/// <param name="db">Context.</param>
/// <param name="clock">Clock.</param>
public sealed class RegistryMonthMarkIntentHandler(EcrDbContext db, IClock clock) : IRecalcIntentHandler
{
    /// <inheritdoc />
    public string Kind => RecalcIntents.RegistryMonthMark;

    /// <inheritdoc />
    public async Task<RecalcIntentOutcome> DispatchAsync(string payloadJson, CancellationToken ct)
    {
        var p = RecalcIntents.Read<RecalcIntents.RegistryMonthMarkPayload>(payloadJson);
        var marked = await RegistryMonthMarks.WriteAsync(db, clock, p.RegistryDefId, ct).ConfigureAwait(false);
        return new RecalcIntentOutcome(true, marked);
    }
}
