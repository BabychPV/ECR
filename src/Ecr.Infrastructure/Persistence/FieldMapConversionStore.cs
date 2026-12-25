// src/Ecr.Infrastructure/Persistence/FieldMapConversionStore.cs
using System.Data;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>✎ D-603 крок 10: реалізація <see cref="IFieldMapConversionStore"/> над <see cref="EcrDbContext"/>.</summary>
/// <remarks>
/// ⚠ Звернень — сталий набір незалежно від кількості мапінгів і документів: кандидати з усіма ознаками — один запит;
/// B2 — один; комірки людини — одна команда (<see cref="HumanCellsSql"/>) на весь перелік цілей.
/// </remarks>
public sealed class FieldMapConversionStore(EcrDbContext db) : IFieldMapConversionStore
{
    /// <summary>
    /// Комірки цілей (<c>@cells</c>: таблиця, колонка, рядок, прив'язка), які зараз несуть значення людини: оригінальні
    /// екземпляри таблиці (<c>SheetCopyId IS NULL</c> — копії аркуша інтеграція не пише), живий рядок, непорожнє введене
    /// значення, остання зміна в журналі — людська, позначки ручного значення ще немає.
    /// </summary>
    /// <remarks>
    /// ⛔ «Людська» — рівно те правило, яким legacy-синк НЕ перезаписує комірку (<c>IntegrationCellPatcher.ManualCellsSql</c>:
    /// останній запис <c>aud.CellChange</c> комірки з походженням із <see cref="CellChangeOrigins.HumanOriginsSql"/>), тож
    /// після переводу людське значення лишається там само, де його лишав legacy. Порожня комірка, яку людина стерла, —
    /// не значення: прив'язка її заповнить (дефект legacy, через який стерте не поверталося ніколи, <c>D-603</c>).
    /// The column is compared by its CODE, as the patcher does: after a move to another template version the cell stands under the new column and
    /// its history under the old one. The newest entry is the one with the highest number: clocks of two servers differ. One range of
    /// <c>IX_CellChange_Cell (DocumentId, TableRowId)</c> for a row; every join carries <c>PeriodKey</c> (WR-05).
    /// </remarks>
    internal const string HumanCellsSql = $"""
        SELECT s.b AS BindingId, s.c AS ColumnDefId, s.r AS RowKey, r.PeriodKey, r.Id AS TableRowId, i.Id AS TableInstanceId
          FROM OPENJSON(@cells) WITH (b int '$.b', t int '$.t', c int '$.c', r nvarchar(100) '$.r') AS s
          JOIN cfg.ColumnDef AS cd ON cd.Id = s.c
          JOIN doc.TableInstance AS i
            ON i.TableDefId = s.t AND i.SheetCopyId IS NULL
          JOIN doc.TableRow AS r
            ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = s.r AND r.IsDeleted = 0
          JOIN doc.CellValue AS v
            ON v.PeriodKey = r.PeriodKey AND v.TableRowId = r.Id AND v.ColumnDefId = s.c
           AND v.IsEmpty = 0 AND v.IsCalculated = 0
         CROSS APPLY (SELECT TOP (1) ch.ChangedAt, ch.Id
                        FROM aud.CellChange AS ch
                        JOIN cfg.ColumnDef AS known ON known.Id = ch.ColumnDefId AND known.Code = cd.Code
                       WHERE ch.DocumentId = i.DocumentId AND ch.TableRowId = r.Id
                       ORDER BY ch.Id DESC) AS newest
          JOIN aud.CellChange AS lc
            ON lc.ChangedAt = newest.ChangedAt AND lc.Id = newest.Id AND lc.PeriodKey = r.PeriodKey
         WHERE lc.Origin IN ({CellChangeOrigins.HumanOriginsSql})
           AND NOT EXISTS (SELECT 1 FROM doc.CellFormulaOverride AS o
                            WHERE o.PeriodKey = r.PeriodKey AND o.TableRowId = r.Id AND o.ColumnDefId = s.c)
        """;

    /// <summary>Лічильник комірок людини на ціль.</summary>
    internal const string CountHumanCellsSql = $"""
        SET NOCOUNT ON;
        WITH h AS (
        {HumanCellsSql}
        )
        SELECT h.ColumnDefId, h.RowKey, COUNT(*) AS Cells FROM h GROUP BY h.ColumnDefId, h.RowKey;
        """;

    /// <summary>Позначки «ручне значення замість PI» на комірках людини; назад — скільки на прив'язку.</summary>
    internal const string KeepHumanCellsSql = $"""
        SET NOCOUNT ON;
        DECLARE @marked TABLE (BindingId int NOT NULL);
        WITH h AS (
        {HumanCellsSql}
        )
        INSERT INTO doc.CellFormulaOverride
            (PeriodKey, TableRowId, ColumnDefId, TableInstanceId, Reason, SetByUserId, SetAt, SourceKind, BindingId)
        OUTPUT inserted.BindingId INTO @marked
        SELECT h.PeriodKey, h.TableRowId, h.ColumnDefId, h.TableInstanceId, @reason, @user, @at, 1, h.BindingId
          FROM h;
        SELECT BindingId, COUNT(*) AS Cells FROM @marked GROUP BY BindingId;
        """;

    /// <inheritdoc />
    public Task<bool> TemplateVersionExistsAsync(int templateVersionId, CancellationToken ct)
        => db.TemplateVersions.AsNoTracking().AnyAsync(v => v.Id == templateVersionId, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<FieldMapConversionCandidate>> FindCandidatesAsync(FieldMapConversionScope scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var query =
            from m in db.EntityFieldMaps.AsNoTracking()
            where m.TargetKind == FieldTargetKind.Column && m.TargetColumnDefId != null && m.TargetRowKey != null
            join c in db.ColumnDefs.AsNoTracking() on m.TargetColumnDefId equals c.Id
            join t in db.TableDefs.AsNoTracking() on c.TableDefId equals t.Id
            join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
            select new { Map = m, Column = c, Table = t, Sheet = s };

        if (scope.SourceEntityId is { } entityId)
        {
            query = query.Where(x => x.Map.SourceEntityId == entityId);
        }

        if (scope.TableDefId is { } tableDefId)
        {
            query = query.Where(x => x.Table.Id == tableDefId);
        }

        if (scope.TemplateVersionId is { } versionId)
        {
            query = query.Where(x => x.Sheet.TemplateVersionId == versionId);
        }

        var rows = await query
            .OrderBy(x => x.Table.Id)
            .ThenBy(x => x.Column.Ordinal)
            .ThenBy(x => x.Map.TargetRowKey)
            .ThenBy(x => x.Map.Id)
            .Select(x => new
            {
                x.Map,
                x.Column,
                x.Table,
                SheetDeleted = x.Sheet.IsDeleted,
                x.Sheet.TemplateVersionId,
                Shared = db.EntityFieldMaps.Count(o => o.TargetColumnDefId == x.Map.TargetColumnDefId
                                                       && o.TargetRowKey == x.Map.TargetRowKey),
                Taken = db.CellSourceBindings.Any(b => b.IsActive && b.ColumnDefId == x.Column.Id
                                                       && b.RowKey == x.Map.TargetRowKey),
                RowExists = db.RowDefs.Any(r => r.TableDefId == x.Table.Id && r.RowKeyValue == x.Map.TargetRowKey
                                                && !r.IsDeleted),
            })
            .Take(IFieldMapConversionStore.MaxCandidates + 1)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. rows.Select(r => new FieldMapConversionCandidate(
            r.Map, r.Column, r.Table, r.SheetDeleted, r.TemplateVersionId, r.Shared, r.Taken, r.RowExists))];
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Та сама умова, якою legacy-синк знаходить екземпляри періодів «до X» (<c>MaterializeCollectedDataJob</c>,
    /// <see cref="MappingTargetResolver.Correspondences"/>): таблиця іншої версії того самого шаблону, а версія мапінгу в
    /// шкалі проєкту починається пізніше за період екземпляра. Закриті періоди не рахуються — туди не пише ні legacy, ні
    /// прив'язка.
    /// </remarks>
    public async Task<IReadOnlySet<int>> VersionSplitTablesAsync(IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableDefIds);

        var ids = tableDefIds.Distinct().ToList();
        var split = await (
                from k in MappingTargetResolver.Correspondences(db)
                where ids.Contains(k.MapTableDefId)
                from v in db.ProjectTemplateVersions.AsNoTracking()
                where v.TemplateVersionId == k.MapVersionId
                from i in db.TableInstances.AsNoTracking().OriginalOnly()
                where i.TableDefId == k.TableDefId && i.PeriodKeyValue < v.FromPeriodKey
                join d in db.Documents.AsNoTracking() on i.DocumentId equals d.Id
                where d.ProjectId == v.ProjectId
                join p in db.Periods.AsNoTracking()
                    on new { d.ProjectId, i.PeriodKeyValue } equals new { p.ProjectId, p.PeriodKeyValue }
                where p.State != PeriodState.Closed
                select k.MapTableDefId)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return split.ToHashSet();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<(int ColumnDefId, string RowKey), int>> CountHumanCellsAsync(
        IReadOnlyCollection<ConvertedCellTarget> cells, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cells);
        if (cells.Count == 0)
        {
            return new Dictionary<(int, string), int>();
        }

        var rows = await db.Database
            .SqlQueryRaw<HumanCellCount>(CountHumanCellsSql, CellsParameter(cells))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.ToDictionary(r => (r.ColumnDefId, r.RowKey), r => r.Cells);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, int>> KeepHumanCellsAsManualAsync(
        IReadOnlyCollection<ConvertedCellTarget> cells, string reason, int userId, DateTime at, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cells);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (cells.Count == 0)
        {
            return new Dictionary<int, int>();
        }

        var rows = await db.Database
            .SqlQueryRaw<MarkedCount>(
                KeepHumanCellsSql,
                CellsParameter(cells),
                new SqlParameter("@reason", SqlDbType.NVarChar, 1000) { Value = reason },
                new SqlParameter("@user", SqlDbType.Int) { Value = userId },
                new SqlParameter("@at", SqlDbType.DateTime2) { Value = at })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.ToDictionary(r => r.BindingId, r => r.Cells);
    }

    private static SqlParameter CellsParameter(IReadOnlyCollection<ConvertedCellTarget> cells)
        => new("@cells", SqlDbType.NVarChar, -1)
        {
            Value = JsonSerializer.Serialize(cells.Select(c => new { b = c.BindingId, t = c.TableDefId, c = c.ColumnDefId, r = c.RowKey })),
        };

    /// <summary>Рядок <see cref="CountHumanCellsSql"/>.</summary>
    internal sealed class HumanCellCount
    {
        public int ColumnDefId { get; init; }

        public string RowKey { get; init; } = null!;

        public int Cells { get; init; }
    }

    /// <summary>Рядок <see cref="KeepHumanCellsSql"/>.</summary>
    internal sealed class MarkedCount
    {
        public int BindingId { get; init; }

        public int Cells { get; init; }
    }
}
