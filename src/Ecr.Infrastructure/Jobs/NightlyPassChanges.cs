using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// F27: what changed for all documents of a night. What an input is, is said at <see cref="NightlyInputChangeQuery"/>; the year button asks
/// the same about one document there.
/// </summary>
/// <remarks>
/// <para>
/// The changes that belong to no document (registries, publications, the journal of the structure) are read once, from the oldest moment of
/// the night, and compared in memory with the moment of every document. A document that is skipped keeps its moment, so the next night asks
/// about the same change again: only the reading is shared, no change is forgotten.
/// </para>
/// <para>
/// ⛔ Nothing is cut. Of the journals only the LATEST time per registry, methodology or template version is read - a change at or after a
/// moment exists exactly when the latest one is - so the answer is as long as the number of things that changed, not as the journal. The
/// changes of the documents themselves and what they depend on are asked for <see cref="DocumentsAtOnce"/> documents at a time; above it the
/// question is asked again for the next ones.
/// </para>
/// <para>
/// A change written after the read is not seen this night. It is found the next one: the moment of a skipped document stays, and the one of
/// a recalculated document lies <see cref="RecalculationJob.NightlyInputsSkew"/> before its run.
/// </para>
/// </remarks>
internal static class NightlyPassChanges
{
    /// <summary>For how many documents one statement asks.</summary>
    internal const int DocumentsAtOnce = 200;

    /// <summary>The first change of every document after its own moment, in the order of the probes; <c>null</c> - none.</summary>
    /// <param name="db">Context.</param>
    /// <param name="probes">Documents, each with its moment.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="documentsAtOnce">For how many documents one statement asks.</param>
    public static async Task<IReadOnlyList<NightlyReason?>> FirstChangesAsync(
        EcrDbContext db, IReadOnlyList<NightlyInputProbe> probes, CancellationToken ct, int documentsAtOnce = DocumentsAtOnce)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(probes);

        return probes.Count == 0
            ? []
            : await FirstChangesAsync(
                db, probes, await SharedChangesAsync(db, probes, ct).ConfigureAwait(false), ct, documentsAtOnce).ConfigureAwait(false);
    }

    /// <summary>The same with shared changes that have been read already: a part of the documents can be asked again without them.</summary>
    /// <param name="db">Context.</param>
    /// <param name="probes">Documents, each with its moment.</param>
    /// <param name="changes">Shared changes, read for these documents or for more.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="documentsAtOnce">For how many documents one statement asks.</param>
    public static async Task<IReadOnlyList<NightlyReason?>> FirstChangesAsync(
        EcrDbContext db, IReadOnlyList<NightlyInputProbe> probes, IReadOnlyList<SharedChange> changes, CancellationToken ct,
        int documentsAtOnce = DocumentsAtOnce)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(probes);
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(documentsAtOnce);

        var reasons = new List<NightlyReason?>(probes.Count);
        foreach (var part in probes.Chunk(documentsAtOnce))
        {
            var own = await OwnChangesAsync(db, part, ct).ConfigureAwait(false);

            // A registry or a methodology counts only for the documents that depend on it; asked where nothing earlier was found.
            var asked = Enumerable.Range(0, part.Length)
                .Where(i => own[i] is not (NightlyReason.CellEdits or NightlyReason.Instances)
                            && changes.Any(c => c.Scope is RegistryScope or MethodologyScope && c.Id is not null && c.At >= Utc(part[i].Since)))
                .ToList();
            IReadOnlyList<NightlyDependence> read = asked.Count == 0
                ? []
                : await NightlyChangeDependence.ReadAsync(
                    db, [.. asked.Select(i => part[i])], changes.Any(c => c.Scope == RegistryScope && c.Id is not null), ct)
                    .ConfigureAwait(false);
            var dependence = asked.Zip(read).ToDictionary(x => x.First, x => x.Second);
            for (var i = 0; i < part.Length; i++)
            {
                reasons.Add(First(part[i], own[i], changes, dependence.GetValueOrDefault(i)));
            }
        }

        return reasons;
    }

    /// <summary>The reason with the lowest number, as the statement for one document gives it.</summary>
    private static NightlyReason? First(
        NightlyInputProbe probe, NightlyReason? own, IReadOnlyList<SharedChange> changes, NightlyDependence? dependence)
    {
        if (own is NightlyReason.CellEdits or NightlyReason.Instances)
        {
            return own;
        }

        var since = Utc(probe.Since);
        return changes
            .Where(c => c.At >= since && Concerns(c, probe, dependence))
            .Select(c => (NightlyReason?)c.Kind)
            .Append(own)
            .Min();
    }

    /// <summary>What is not known concerns the document.</summary>
    private static bool Concerns(SharedChange change, NightlyInputProbe probe, NightlyDependence? dependence)
        => change.Id is not { } id || change.Scope switch
        {
            TemplateVersionScope => Array.IndexOf(probe.TemplateVersionIds, id) >= 0,
            MethodologyScope => dependence?.Methodologies.Contains(id) ?? true,
            RegistryScope => dependence?.Registries?.Contains(id) ?? true,
            _ => true,
        };

    private const int EveryDocument = 0;

    private const int RegistryScope = 1;

    private const int MethodologyScope = 2;

    private const int TemplateVersionScope = 3;

    /// <summary>
    /// The latest change per registry, methodology and template version, and of what concerns every document. No id - the record names nothing
    /// that can be found (a purged entry, a version that is gone, a change of several registries). An import is one record without an entry,
    /// an unlinked key is gone: there the registry code is in the text of the record.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="probes">Documents, at least one: the changes are read from the oldest of their moments.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyList<SharedChange>> SharedChangesAsync(
        EcrDbContext db, IReadOnlyList<NightlyInputProbe> probes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(probes);

        var since = probes.Min(p => Utc(p.Since));
        var global = NightlyInputChangeQuery.GlobalStructureEntityTypes;
        var (binding, rowFilter, package, definition, entry, externalKey) = (global[0], global[1], global[2], global[3], global[4], global[5]);
        var (ignored0, ignored1) = (
            NightlyInputChangeQuery.IgnoredStructureEntityTypes[0], NightlyInputChangeQuery.IgnoredStructureEntityTypes[1]);
        var (template, methodology) = (NightlyInputChangeQuery.PublicationEntityTypes[0], NightlyInputChangeQuery.PublicationEntityTypes[1]);
        var (data, publication, journal) = ((int)NightlyReason.Registry, (int)NightlyReason.Publication, (int)NightlyReason.Configuration);
        var rows = await db.Database
            .SqlQuery<SharedChange>($"""
                /* ecr:nightly-changed-globals */
                SELECT c.Kind, c.Scope, c.Id, MAX(c.At) AS At
                  FROM (SELECT {data} AS Kind, {RegistryScope} AS Scope, rd.Id AS Id, rd.DataChangedAt AS At
                          FROM cfg.RegistryDef AS rd
                         WHERE rd.DataChangedAt >= {since}
                        UNION ALL
                        SELECT {publication}, {EveryDocument}, CAST(NULL AS int), pe.ChangedAt
                          FROM aud.PublicationEvent AS pe
                         WHERE pe.ChangedAt >= {since} AND pe.EntityType = {template}
                        UNION ALL
                        SELECT {publication}, {MethodologyScope}, v.MethodologyId, me.ChangedAt
                          FROM aud.PublicationEvent AS me
                          LEFT JOIN calc.MethodologyVersion AS v ON v.Id = me.EntityId
                         WHERE me.ChangedAt >= {since} AND me.EntityType = {methodology}
                        UNION ALL
                        SELECT {journal}, {EveryDocument}, CAST(NULL AS int), gc.ChangedAt
                          FROM aud.StructureChange AS gc
                         WHERE gc.ChangedAt >= {since} AND gc.TemplateVersionId = 0 AND gc.EntityType IN ({binding}, {rowFilter}, {package})
                        UNION ALL
                        SELECT {journal}, {TemplateVersionScope}, vc.TemplateVersionId, vc.ChangedAt
                          FROM aud.StructureChange AS vc
                         WHERE vc.ChangedAt >= {since} AND vc.TemplateVersionId <> 0 AND vc.EntityType NOT IN ({ignored0}, {ignored1})
                        UNION ALL
                        SELECT {journal}, {RegistryScope}, COALESCE(
                                 CASE WHEN sc.EntityType = {definition} THEN NULLIF(sc.EntityId, 0) END,
                                 CASE WHEN sc.EntityType = {entry}
                                      THEN (SELECT e.RegistryDefId FROM dic.RegistryEntry AS e WHERE e.Id = sc.EntityId) END,
                                 CASE WHEN sc.EntityType = {externalKey}
                                      THEN (SELECT e.RegistryDefId FROM dic.RegistryExternalKey AS k
                                              JOIN dic.RegistryEntry AS e ON e.Id = k.RegistryEntryId WHERE k.Id = sc.EntityId) END,
                                 (SELECT rd.Id FROM cfg.RegistryDef AS rd WHERE rd.Code = named.Code)), sc.ChangedAt
                          FROM aud.StructureChange AS sc
                         CROSS APPLY (SELECT CASE WHEN ISJSON(sc.NewJson) = 1 THEN sc.NewJson WHEN ISJSON(sc.OldJson) = 1 THEN sc.OldJson END AS Text) AS j
                         CROSS APPLY (SELECT COALESCE(JSON_VALUE(j.Text, '$.registryCode'), JSON_VALUE(j.Text, '$.registry')) COLLATE DATABASE_DEFAULT AS Code) AS named
                         WHERE sc.ChangedAt >= {since} AND sc.TemplateVersionId = 0 AND sc.EntityType IN ({definition}, {entry}, {externalKey})
                       ) AS c
                 GROUP BY c.Kind, c.Scope, c.Id
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. rows.Select(r => r with { At = DateTime.SpecifyKind(r.At, DateTimeKind.Utc) })];
    }

    /// <summary>
    /// The first change of the documents themselves, of their months and of the documents they read, in the order of the probes: the branches
    /// 1, 2 and 6-9 of <see cref="NightlyInputChangeQuery"/>. One index seek per document and journal, as when each was asked alone.
    /// </summary>
    private static async Task<NightlyReason?[]> OwnChangesAsync(EcrDbContext db, NightlyInputProbe[] probes, CancellationToken ct)
    {
        var documents = JsonSerializer.Serialize(probes.Select((probe, i) => new
        {
            n = i,
            d = probe.DocumentId,
            p = probe.ProjectId,
            s = Utc(probe.Since).ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture),
            src = probe.SourceDocumentIds,
        }));
        var approved = (byte)DocumentStatus.Approved;
        var changesNothing = (byte)ApprovalEvent.ChangesNothing;
        var (recalc, calcError, calcResolved) =
            (CellChangeOrigins.Recalculation, CellChangeOrigins.CalcError, CellChangeOrigins.CalcErrorResolved);
        var rows = await db.Database
            .SqlQuery<OwnChange>(WithSheetStart($"""
                /* ecr:nightly-changed-documents */
                SELECT q.N AS N, CASE
                  WHEN EXISTS (SELECT 1 FROM aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId)))
                                WHERE c.DocumentId = q.DocumentId AND c.ChangedAt >= q.Since
                                  AND c.Origin NOT IN ({recalc}, {calcError}, {calcResolved}))
                    OR EXISTS (SELECT 1 FROM aud.RowChange AS rc WITH (FORCESEEK (IX_RowChange_Document (DocumentId)))
                                WHERE rc.DocumentId = q.DocumentId AND rc.ChangedAt >= q.Since
                                  AND (NOT (/*mark of another month: rc*/)
                                       OR NOT EXISTS (SELECT 1 FROM calc.CalculationRun AS mr
                                                        JOIN cfg.TableDef AS mt ON mt.Id = rc.TableDefId
                                                       WHERE mr.ProjectId = q.ProjectId AND mr.PeriodKey = rc.PeriodKey
                                                         AND mr.Status = N'Current'
                                                         AND (mr.DocumentId IS NULL OR mr.DocumentId = q.DocumentId)
                                                         AND COALESCE(/*start, if it calculated the sheet*/, mr.InputsAsOfUtc, mr.StartedAt)
                                                             > rc.ChangedAt)))
                    THEN 1
                  WHEN EXISTS (SELECT 1 FROM doc.TableInstance AS ti WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                                WHERE ti.PeriodKey IN (SELECT p.PeriodKey FROM doc.Period AS p WHERE p.ProjectId = q.ProjectId)
                                  AND ti.DocumentId = q.DocumentId
                                  AND (ti.CreatedAt >= q.Since OR ti.ModifiedAt >= q.Since))
                    THEN 2
                  WHEN EXISTS (SELECT 1 FROM doc.Period AS pp
                                WHERE pp.ProjectId = q.ProjectId AND pp.StateChangedAt >= q.Since)
                    OR EXISTS (SELECT 1 FROM doc.DocumentPeriodReopen AS dr
                                WHERE dr.DocumentId = q.DocumentId AND (dr.OpenedAt >= q.Since OR dr.ClosedAt >= q.Since))
                    THEN 6
                  WHEN EXISTS (SELECT 1 FROM wf.ApprovalEvent AS e WITH (FORCESEEK (IX_ApprovalEvent_DocumentAt (DocumentId)))
                                WHERE e.DocumentId = q.DocumentId AND e.At >= q.Since AND e.FromStatus = {approved}
                                  AND e.Action <> {changesNothing})
                    THEN 7
                  WHEN EXISTS (SELECT 1
                                 FROM OPENJSON(q.Sources) AS s
                                 JOIN doc.Document AS sd WITH (FORCESEEK (PK_Document (Id))) ON sd.Id = CAST(s.[value] AS bigint)
                                WHERE EXISTS (SELECT 1 FROM aud.CellChange AS sc WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId)))
                                               WHERE sc.DocumentId = sd.Id AND sc.ChangedAt >= q.Since
                                                 AND sc.Origin NOT IN ({recalc}, {calcError}, {calcResolved}))
                                   OR EXISTS (SELECT 1 FROM doc.Period AS sp
                                                JOIN calc.CalculationRun AS sr WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                                                  ON sr.ProjectId = sp.ProjectId AND sr.PeriodKey = sp.PeriodKey AND sr.DocumentId = sd.Id
                                               WHERE sp.ProjectId = sd.ProjectId
                                                 AND sr.Status = N'Current' AND COALESCE(sr.FinishedAt, sr.StartedAt) >= q.Since)
                                   OR EXISTS (SELECT 1 FROM wf.ApprovalEvent AS se WITH (FORCESEEK (IX_ApprovalEvent_DocumentAt (DocumentId)))
                                               WHERE se.DocumentId = sd.Id AND se.At >= q.Since AND se.Action <> {changesNothing}))
                    THEN 8
                  WHEN EXISTS (SELECT 1 FROM doc.Document AS dm WHERE dm.Id = q.DocumentId AND dm.ModifiedAt >= q.Since)
                    THEN 9
                  ELSE 0
                END AS Code
                  FROM OPENJSON({documents})
                       WITH (N int '$.n', DocumentId bigint '$.d', ProjectId int '$.p', Since datetime2(7) '$.s',
                             Sources nvarchar(max) '$.src' AS JSON) AS q
                """))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var reasons = new NightlyReason?[probes.Length];
        foreach (var row in rows)
        {
            reasons[row.N] = row.Code == 0 ? null : (NightlyReason)row.Code;
        }

        return reasons;
    }

    /// <summary>
    /// The text of the night. A night writes marks "another month changed" itself and then calculates the marked months, so a mark counts only
    /// until a run that starts later and calculated its sheet. ⛔ A run of another sheet does not: then the moment of the inputs it took over is
    /// compared, as in the boundary of the night.
    /// </summary>
    private static FormattableString WithSheetStart(FormattableString sql)
        => OutOfDateMarks.Written(FormattableStringFactory.Create(
            sql.Format.Replace("/*start, if it calculated the sheet*/", FullCalculation.SinceOfSheet("mr", "mt.SheetDefId"), StringComparison.Ordinal),
            sql.GetArguments()));

    private static DateTime Utc(DateTime value)
        => value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    /// <summary>The latest change of something that belongs to no document.</summary>
    /// <param name="Kind">The <see cref="NightlyReason"/> it gives.</param>
    /// <param name="Scope">What <paramref name="Id"/> is; <see cref="EveryDocument"/> - the change concerns every document.</param>
    /// <param name="Id">The registry, methodology or template version; <c>null</c> - not known.</param>
    /// <param name="At">When it changed last (UTC).</param>
    internal sealed record SharedChange(int Kind, int Scope, int? Id, DateTime At);

    /// <summary>The number of a probe and its reason; 0 - none.</summary>
    private sealed record OwnChange(int N, int Code);
}
