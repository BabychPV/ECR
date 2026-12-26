// src/Ecr.Infrastructure/Jobs/MaterializeCollectedDataJob.CellBindings.cs
using System.Data;
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Sources;
using Ecr.Application.Sources.CellBindings;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.Domain.Errors;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ D-603: прив'язки комірок місячних колонок до PI (<c>ext.CellSourceBinding</c>) — згортка за ВЛАСНИМ вікном комірки,
/// значення PI в <c>ext.CellSourceValue</c> ЗАВЖДИ, запис у комірку — лише без позначки ручного значення.
/// </summary>
/// <remarks>
/// ⛔ Продуктивність (вимога людини 18.12: «максимально продуктивно на тисячі документів»). Вікно прив'язки залежить
/// лише від (прив'язка, період), а не від документа, тож і згортка одна на (прив'язка, період) — для всіх документів.
/// Звернень до бази за прогін — сталий набір, НЕ залежний від кількості документів і місяців:
/// <list type="number">
/// <item>прив'язки таблиці екземпляра, яких живить сутність задачі (<c>IX_CellSourceBinding_Table</c>);</item>
/// <item>періоди проєкту в досяжності вікон (±<see cref="BindingReachMonths"/> міс.) зі станом і архівом;</item>
/// <item>екземпляри таблиці в цих періодах у всіх документах проєкту;</item>
/// <item>на кожне ПОЛЕ (тег) — ОДНЕ читання <c>ext.RawDataPoint</c> за об'єднаним проміжком усіх вікон (стеля
/// <see cref="PointCeilingPerField"/>; понад неї — поштучно за вікном), плюс дві межові точки для згорток за часом і
/// позначки видалення лише для порожніх вікон;</item>
/// <item>значення PI в усі екземпляри І відбір комірок, які треба писати, — ОДНА команда (<see cref="SyncCellsSql"/>):
/// клієнт шле лише згортки (прив'язка × період), розмноження на екземпляри, <c>MERGE ext.CellSourceValue</c> і
/// порівняння з чинним значенням комірки — на сервері; назад іде лише те, що змінилося;</item>
/// <item>журнал покриття — один <c>SaveChanges</c>.</item>
/// </list>
/// Запис у комірки — тим самим <c>ICellPatcher</c> (D-118, другого шляху запису немає) і ЛИШЕ для екземплярів, де
/// значення справді змінилося: повторний прогін без нових точок не кличе патчер зовсім (ні аудиту, ні «дотику» рядка,
/// ні перерахунку).
///
/// ⛔ Задачу з <see cref="MaterializeTask.CellBindings"/> = <c>true</c> постановка дає ОДНІЙ задачі на (сутність, проєкт,
/// період, таблиця); решта задач того самого прогону цю гілку пропускають — інакше N задач документів згорнули б усе N
/// разів.
///
/// ⚠ Ручне значення (D-461/D-603): позначка <c>doc.CellFormulaOverride</c> на комірці — комірку не пишемо
/// (<c>ConflictKeptManual</c> лише коли значення PI змінилося, а не щопрогону), значення PI в <c>CellSourceValue</c> —
/// пишемо. Без позначки — пише патчер з <see cref="IntegrationCellValue.Governed"/>: «ручне» вирішує позначка, не журнал.
///
/// ⚠ Вікно, що виходить за період (M12 до наступного року, M1 від попереднього; зсунуте 26-те–25-те в місячному
/// проєкті): прогін періоду P згортає й сусідні періоди, чиї вікна прив'язок перетинають інтервал збору задачі. Закритий
/// сусід — значення PI зберігається (відповідь 11), комірки не пишуться, подія <c>SkippedPeriodClosed</c>.
///
/// ⚠ Обмеження першої версії: B2 (екземпляр періоду «до X» на таблиці старої версії) прив'язок не отримує — прив'язка
/// живе на таблиці своєї версії; таблиці Q-17 прив'язувати заборонено (API, план §8).
/// </remarks>
public sealed partial class MaterializeCollectedDataJob
{
    /// <summary>Досяжність вікна прив'язки від місяця колонки: вікно ≤ 366 діб, зсув ≤ 12 місяців — плюс запас.</summary>
    private const int BindingReachMonths = 13;

    /// <summary>Наслідок гілки прив'язок для решти задачі.</summary>
    /// <param name="Applied">Скільки комірок записано.</param>
    /// <param name="UnitFailures">Прив'язки, чиє значення не переводиться в одиницю цілі (відмова — в кінці задачі).</param>
    /// <param name="PeriodClosedRecorded">За період задачі вже лежить <c>SkippedPeriodClosed</c> — гілці мапінгів не дублювати.</param>
    /// <param name="Failure">Documents that could not be written: thrown at the end of the job, after the field mappings.</param>
    private sealed record CellBindingRun(
        int Applied, IReadOnlyList<string> UnitFailures, bool PeriodClosedRecorded, Exception? Failure = null)
    {
        public static CellBindingRun None { get; } = new(0, [], false);
    }

    /// <summary>Прив'язка разом із полем-якорем і колонкою.</summary>
    /// <remarks>
    /// <c>Month</c> is that of the column or of the row; <c>null</c> - one number for the whole year. <c>OfYearTable</c>: the column has no
    /// month, so the table keeps the cell in the first month of the year (<c>MaterializeCollectedDataJob.YearCells.cs</c>); a project
    /// without months keeps it in each period.
    /// </remarks>
    private sealed record BoundCell(
        CellSourceBinding Binding,
        string Field,
        int? SourceUnitId,
        int? TargetUnitId,
        int? Month,
        string ColumnCode,
        CellDataType DataType,
        byte? Scale,
        bool OfYearTable)
    {
        public string Address => $"{Binding.RowKey}:{ColumnCode}";
    }

    /// <summary>Період проєкту в досяжності вікон.</summary>
    private sealed record BindingPeriod(int Key, DateOnly Start, DateOnly End, PeriodState State, bool Archived)
    {
        /// <summary>У період пише матеріалізація (D-118).</summary>
        public bool Writable => State is PeriodState.Open or PeriodState.Grace;

        /// <summary>Закритий (не <c>Scheduled</c>): подія <c>SkippedPeriodClosed</c>.</summary>
        public bool Closed => State is not (PeriodState.Open or PeriodState.Grace or PeriodState.Scheduled);
    }

    /// <summary>Вікно прив'язки в періоді.</summary>
    /// <param name="Cell">The bound cell.</param>
    /// <param name="Period">The month whose points are folded.</param>
    /// <param name="Range">The window.</param>
    /// <param name="Through">The month the cell is written from: its state decides whether the number may come.</param>
    /// <param name="Kept">The month that keeps the cell, its mark and its value of PI.</param>
    private sealed record BindingWindow(
        BoundCell Cell, BindingPeriod Period, Domain.Entities.Documents.Period.UtcRange Range, BindingPeriod Through, int Kept);

    /// <summary>Згортка вікна: значення PI і що писати в комірку.</summary>
    /// <param name="Window">Вікно.</param>
    /// <param name="Value">Значення PI в одиниці цілі (масштаб сховища); <c>null</c> — немає придатних точок.</param>
    /// <param name="PercentGood">Покриття, %.</param>
    /// <param name="PointCount">Точок із числом у вікні.</param>
    /// <param name="Write">Писати в комірку: число або очищення (D-462); <c>false</c> — «немає даних», комірку не чіпати.</param>
    private sealed record BindingFold(
        BindingWindow Window, decimal? Value, decimal? PercentGood, int PointCount, bool Write);

    /// <summary>Екземпляр таблиці документа.</summary>
    private sealed record BoundInstance(long Id, long DocumentId, int PeriodKey);

    /// <summary>Комірка, яку треба писати чи позначити подією (<see cref="SyncCellsSql"/>).</summary>
    internal sealed class BindingCellToWrite
    {
        public long TableInstanceId { get; init; }

        public int PeriodKey { get; init; }

        public int BindingId { get; init; }

        /// <summary>Позначка ручного значення: не писати; рядок повернуто лише тому, що значення PI змінилося.</summary>
        public bool Overridden { get; init; }

        /// <summary>The job of a later month has stored its number of the whole year meanwhile: this one is not written.</summary>
        public bool Superseded { get; init; }
    }

    /// <summary>
    /// Значення PI в УСІ екземпляри таблиці проєкту І відбір комірок до запису — одна команда: згортки
    /// (<c>@folds</c>: прив'язка × період) розмножує на екземпляри сервер, <c>MERGE ext.CellSourceValue</c> кладе змінене в
    /// <c>@changed</c>, далі — комірки до запису (<c>@cells</c>: згортки з <c>Write</c> у відкритих періодах, значення вже
    /// в масштабі колонки).
    /// </summary>
    /// <remarks>
    /// <para>
    /// ⛔ Продуктивність (заміри D-603, <c>docs/build/perf/D603-cell-binding-perf.md</c>): доти клієнт слав 60·N рядків
    /// значень пачками по 5 000 і 60·N адрес комірок, а назад отримував стан КОЖНОЇ комірки (N = 5 000: 60 команд <c>MERGE</c>,
    /// 300 000 рядків стану, ≈ 27 с на прогін без змін). Тепер параметри — розміром у кількість згорток, а назад іде лише
    /// те, що треба писати (прогін без змін — нуль рядків).
    /// </para>
    /// <para>
    /// ⚠ Екземпляри — ті самі, що читає крок (3) (<c>OriginalOnly</c>: <c>SheetCopyId IS NULL</c>, таблиця, документи
    /// проєкту, періоди згорток); екземпляр, що з'явився між ними, отримує значення PI, а комірку — наступним прогоном.
    /// </para>
    /// <para>
    /// ⚠ <c>HOLDLOCK</c>: дві задачі сусідніх періодів можуть згортати той самий період одночасно — без нього
    /// <c>MERGE</c> ловить порушення PK. Незмінений рядок не оновлюється (<c>EXCEPT</c> порівнює й <c>NULL</c>):
    /// повторний прогін без нових точок не пише в таблицю нічого, а <c>FoldedAt</c> — мить, коли значення стало таким.
    /// </para>
    /// <para>
    /// ⚠ «Незмінне» — оптимізація, а не суддя (те саме правило, що доти робив клієнт): збіг лише для числа, введеного (не
    /// обчисленого) й непорожнього, рівного значенню в масштабі колонки; очищення — незмінне, якщо рядка чи значення
    /// немає або комірка вже явно порожня. Інакше вирішує патчер тим самим критерієм, що й доти (<c>Unchanged</c>,
    /// U-22). <c>CASE</c>, а не <c>NOT (…)</c>: невідоме (<c>NULL</c>) порівняння — «змінене», а не «незмінне».
    /// Кожне з'єднання несе <c>PeriodKey</c> (WR-05: таблиці на <c>ps_ByPeriodKey</c>).
    /// </para>
    /// <para>
    /// pi-binding-year: a number of the whole year (<c>OfYear</c>) is worked out by the jobs of all months. One that has read its points
    /// before the job of a later month stored its answer (<c>@readAt</c>) does not put an older month back. An older month that answers
    /// because the source has taken the later points back is read after that, so it is stored.
    /// </para>
    /// <para>
    /// F123: the binding marks the numbers of people it finds (<see cref="FieldMapConversionStore.KeepHumanCellsSql"/>). It does not see a save
    /// that is committed after it, nor a year in the archive. So the first value of a binding in an instance looks once more: a cell whose newest
    /// entry in the journal is a number of a person gets the same mark. From then on the mark alone decides. The value and the marks are one
    /// transaction, or a run that ends between them would never look again. A run that stores no first value reads nothing for this.
    /// </para>
    /// </remarks>
    internal const string SyncCellsSql = $"""
        SET NOCOUNT ON;
        SET XACT_ABORT ON;
        DECLARE @changed TABLE (TableInstanceId bigint NOT NULL, PeriodKey int NOT NULL, BindingId int NOT NULL, IsFirst bit NOT NULL,
                                PRIMARY KEY (TableInstanceId, PeriodKey, BindingId));
        {FieldMapConversionStore.FoundTableSql}
        BEGIN TRANSACTION;
        MERGE ext.CellSourceValue WITH (HOLDLOCK) AS t
        USING (SELECT i.Id AS TableInstanceId, f.PeriodKey, f.BindingId, f.Value, f.PercentGood, f.PointCount,
                      f.WindowStartUtc, f.WindowEndUtc, f.OfYear
                 FROM OPENJSON(@folds)
                      WITH (PeriodKey int '$.k',
                            BindingId int '$.b',
                            Value decimal(34, 16) '$.v',
                            PercentGood decimal(5, 2) '$.g',
                            PointCount int '$.n',
                            WindowStartUtc datetime2(3) '$.s',
                            WindowEndUtc datetime2(3) '$.e',
                            OfYear bit '$.y') AS f
                 JOIN doc.TableInstance AS i
                   ON i.PeriodKey = f.PeriodKey AND i.TableDefId = @tableDef AND i.SheetCopyId IS NULL
                 JOIN doc.Document AS d
                   ON d.Id = i.DocumentId AND d.ProjectId = @project) AS s
           ON t.TableInstanceId = s.TableInstanceId AND t.PeriodKey = s.PeriodKey AND t.BindingId = s.BindingId
        WHEN MATCHED AND CASE WHEN s.OfYear = 1 AND t.WindowStartUtc > s.WindowStartUtc AND t.FoldedAt > @readAt THEN 1 ELSE 0 END = 0
                     AND EXISTS (SELECT t.Value, t.PercentGood, t.PointCount, t.WindowStartUtc, t.WindowEndUtc
                                 EXCEPT
                                 SELECT s.Value, s.PercentGood, s.PointCount, s.WindowStartUtc, s.WindowEndUtc)
            THEN UPDATE SET Value = s.Value, PercentGood = s.PercentGood, PointCount = s.PointCount,
                            WindowStartUtc = s.WindowStartUtc, WindowEndUtc = s.WindowEndUtc, FoldedAt = COALESCE(@now, SYSUTCDATETIME())
        WHEN NOT MATCHED BY TARGET
            THEN INSERT (TableInstanceId, PeriodKey, BindingId, Value, PercentGood, PointCount,
                         WindowStartUtc, WindowEndUtc, FoldedAt)
                 VALUES (s.TableInstanceId, s.PeriodKey, s.BindingId, s.Value, s.PercentGood, s.PointCount,
                         s.WindowStartUtc, s.WindowEndUtc, COALESCE(@now, SYSUTCDATETIME()))
        OUTPUT inserted.TableInstanceId, inserted.PeriodKey, inserted.BindingId, CASE WHEN $action = N'INSERT' THEN 1 ELSE 0 END
          INTO @changed (TableInstanceId, PeriodKey, BindingId, IsFirst);

        IF EXISTS (SELECT 1 FROM @changed WHERE IsFirst = 1)
        BEGIN
            -- The journal of all months counts where the table keeps a cell once a year (FieldMapConversionStore.HumanCellsSql, @asked.KeptOnce).
            INSERT @found (BindingId, ColumnDefId, RowKey, Code, PeriodKey, TableRowId, TableInstanceId, DocumentId, TableDefId, FromKey, ToKey, Marked)
            SELECT b.Id, b.ColumnDefId, b.RowKey, cd.Code, r.PeriodKey, r.Id, i.Id, i.DocumentId, i.TableDefId,
                   CASE WHEN y.KeptOnce = 1 THEN i.PeriodKey / 100 * 100 + 1 ELSE i.PeriodKey END,
                   CASE WHEN y.KeptOnce = 1 THEN i.PeriodKey / 100 * 100 + 99 ELSE i.PeriodKey END,
                   0
              FROM @changed AS c
              JOIN ext.CellSourceBinding AS b ON b.Id = c.BindingId
              JOIN cfg.ColumnDef AS cd ON cd.Id = b.ColumnDefId
              JOIN doc.TableInstance AS i ON i.PeriodKey = c.PeriodKey AND i.Id = c.TableInstanceId
              JOIN doc.TableRow AS r
                ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = b.RowKey AND r.IsDeleted = 0
              JOIN doc.CellValue AS v
                ON v.PeriodKey = r.PeriodKey AND v.TableRowId = r.Id AND v.ColumnDefId = b.ColumnDefId AND v.IsEmpty = 0 AND v.IsCalculated = 0
             CROSS JOIN (SELECT CASE WHEN EXISTS (
                                    SELECT 1
                                      FROM cfg.TableDef AS td
                                      JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
                                      JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId
                                      JOIN doc.Project AS j ON j.Id = @project AND j.PeriodKind = 0
                                     WHERE td.Id = @tableDef
                                       AND ((tv.Layout = 1 AND td.LayoutKind IN (0, 3)) OR (@allVersions = 1 AND td.LayoutKind = 0)))
                                THEN 1 ELSE 0 END AS KeptOnce) AS y
             WHERE c.IsFirst = 1
               AND NOT EXISTS (SELECT 1 FROM doc.CellFormulaOverride AS o
                                WHERE o.PeriodKey = r.PeriodKey AND o.TableRowId = r.Id AND o.ColumnDefId = b.ColumnDefId)
            OPTION (RECOMPILE);

            {FieldMapConversionStore.JudgeFoundSql}

            INSERT INTO doc.CellFormulaOverride
                (PeriodKey, TableRowId, ColumnDefId, TableInstanceId, Reason, SetByUserId, SetAt, SourceKind, BindingId)
            SELECT f.PeriodKey, f.TableRowId, f.ColumnDefId, f.TableInstanceId, @reason, b.CreatedByUserId, COALESCE(@now, SYSUTCDATETIME()), 1, f.BindingId
              FROM @found AS f
              JOIN ext.CellSourceBinding AS b ON b.Id = f.BindingId;
        END;
        COMMIT TRANSACTION;

        SELECT i.Id AS TableInstanceId, i.PeriodKey, s.BindingId,
               CAST(CASE WHEN o.TableRowId IS NULL THEN 0 ELSE 1 END AS bit) AS Overridden,
               CAST(CASE WHEN p.BindingId IS NULL THEN 0 ELSE 1 END AS bit) AS Superseded
          FROM OPENJSON(@cells)
               WITH (PeriodKey int '$.k',
                     BindingId int '$.b',
                     RowKey nvarchar(100) '$.r',
                     ColumnDefId int '$.c',
                     Value decimal(34, 16) '$.v',
                     YearStartUtc datetime2(3) '$.y') AS s
          JOIN doc.TableInstance AS i
            ON i.PeriodKey = s.PeriodKey AND i.TableDefId = @tableDef AND i.SheetCopyId IS NULL
          JOIN doc.Document AS d
            ON d.Id = i.DocumentId AND d.ProjectId = @project
          LEFT JOIN doc.TableRow AS r
            ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = s.RowKey AND r.IsDeleted = 0
          LEFT JOIN doc.CellFormulaOverride AS o
            ON o.PeriodKey = i.PeriodKey AND o.TableRowId = r.Id AND o.ColumnDefId = s.ColumnDefId
          LEFT JOIN doc.CellValue AS v
            ON v.PeriodKey = i.PeriodKey AND v.TableRowId = r.Id AND v.ColumnDefId = s.ColumnDefId
         OUTER APPLY (SELECT TOP (1) l.BindingId
                        FROM ext.CellSourceValue AS l
                       WHERE s.YearStartUtc IS NOT NULL AND l.TableInstanceId = i.Id AND l.PeriodKey = i.PeriodKey
                         AND l.BindingId = s.BindingId AND l.WindowStartUtc > s.YearStartUtc) AS p
         WHERE p.BindingId IS NOT NULL
            OR (o.TableRowId IS NOT NULL
                AND EXISTS (SELECT 1 FROM @changed AS c
                             WHERE c.TableInstanceId = i.Id AND c.PeriodKey = i.PeriodKey AND c.BindingId = s.BindingId))
            OR (o.TableRowId IS NULL
                AND CASE
                        WHEN s.Value IS NULL
                            THEN CASE WHEN r.Id IS NULL OR v.TableRowId IS NULL OR v.IsEmpty = 1 THEN 1 ELSE 0 END
                        WHEN v.TableRowId IS NOT NULL AND v.IsEmpty = 0 AND v.IsCalculated = 0 AND v.ValueNumeric = s.Value
                            THEN 1
                        ELSE 0
                    END = 0);
        """;

    /// <summary>Гілка прив'язок комірок (див. опис partial).</summary>
    /// <param name="task">Задача.</param>
    /// <param name="state">Стан періоду задачі.</param>
    /// <param name="periodStart">Перший день періоду задачі.</param>
    /// <param name="periodEnd">Останній день періоду задачі.</param>
    /// <param name="timeZoneId">Пояс проєкту.</param>
    /// <param name="waits">Whether the source has values held back by an approved month.</param>
    /// <param name="ct">Скасування.</param>
    private async Task<CellBindingRun> MaterializeCellBindingsAsync(
        MaterializeTask task,
        PeriodState state,
        DateOnly periodStart,
        DateOnly periodEnd,
        string? timeZoneId,
        bool waits,
        CancellationToken ct)
    {
        if (!task.CellBindings)
        {
            return CellBindingRun.None;
        }

        // (1) Прив'язки таблиці екземпляра, яких живить сутність задачі. RS (Q5): копія аркуша прив'язок не отримує.
        // pi-binding-year: a table kept once a year also has cells of the month of their row and of the whole year.
        var yearCells = monthRouter is { Enabled: true };
        var yearTables = YearSharedTables.Of(db, monthRouter?.AllVersions == true);
        var loaded = await (
                from t in db.TableInstances.AsNoTracking().OriginalOnly()
                where t.Id == task.TableInstanceId && t.PeriodKeyValue == task.PeriodKey
                from b in db.CellSourceBindings.AsNoTracking()
                where b.IsActive && b.TableDefId == t.TableDefId
                join m in db.EntityFieldMaps.AsNoTracking() on b.EntityFieldMapId equals m.Id
                where m.SourceEntityId == task.SourceEntityId && m.IsActive
                join c in db.ColumnDefs.AsNoTracking() on b.ColumnDefId equals c.Id
                where !c.IsDeleted
                      && ((c.IsMonthColumn && c.MonthNumber != null)
                          || (yearCells && !c.IsMonthColumn && yearTables.Any(y => y.Id == t.TableDefId)))
                select new { Binding = b, m.SourceField, m.SourceUnitId, m.TargetUnitId, c.IsMonthColumn, c.MonthNumber, c.Code, c.DataType, c.Scale,
                    OfYear = !c.IsMonthColumn
                             && db.Projects.Any(p => p.Id == task.ProjectId && p.PeriodKind == PeriodKind.Monthly) })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (loaded.Count == 0)
        {
            return CellBindingRun.None;
        }

        var tableDefId = loaded[0].Binding.TableDefId;
        var rowMonths = loaded.Exists(x => !x.IsMonthColumn)
            ? await MonthsOfRowsAsync(tableDefId, ct).ConfigureAwait(false)
            : null;
        var cells = loaded
            .Select(x => new BoundCell(
                x.Binding, x.SourceField, x.SourceUnitId, x.TargetUnitId,
                x.IsMonthColumn ? x.MonthNumber : rowMonths?.GetValueOrDefault(x.Binding.RowKey),
                x.Code, x.DataType, x.Scale, OfYearTable: x.OfYear))
            .ToList();

        // The bound cells of a table are folded for all documents at once. A refresh that only needs the answer of a reading takes its turn and
        // looks whether somebody has done it for that reading.
        var key = new SourceFoldMarks.Key(task.SourceEntityId, task.ProjectId, tableDefId, task.PeriodKey);
        using var turn = marks is not null && task.SettledSince is not null ? await marks.EnterAsync(key, ct).ConfigureAwait(false) : null;
        if (task.SettledSince is { } readAt)
        {
            if (await SettledAsync(task, cells, marks?.Find(key), readAt, ct).ConfigureAwait(false) is { } failures)
            {
                return new CellBindingRun(0, failures, false);
            }
        }

        var startedAt = clock?.UtcNow;
        var zone = SiteTimeZone.Create(timeZoneId).ToTimeZoneInfo();
        var unitFailures = new List<string>();

        // (2) Періоди проєкту в досяжності вікон — з тим самим правилом архіву, що й задача (P6b).
        var reachFrom = periodStart.AddMonths(-BindingReachMonths);
        var reachTo = periodEnd.AddMonths(BindingReachMonths);
        var periodRows = await db.Periods
            .AsNoTracking()
            .Where(p => p.ProjectId == task.ProjectId && p.PeriodEnd >= reachFrom && p.PeriodStart <= reachTo)
            .Select(p => new
            {
                p.PeriodKeyValue,
                p.PeriodStart,
                p.PeriodEnd,
                p.State,
                LastArchiveDirection = db.ArchiveRuns
                    .Where(r => r.ProjectId == p.ProjectId && r.Status == "Completed"
                                && r.FromPeriodKey <= p.PeriodKeyValue && r.ToPeriodKey >= p.PeriodKeyValue)
                    .OrderByDescending(r => r.StartedAt)
                    .Select(r => r.Direction)
                    .FirstOrDefault(),
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var periods = periodRows
            .Select(p => new BindingPeriod(
                p.PeriodKeyValue, p.PeriodStart, p.PeriodEnd,
                p.PeriodKeyValue == task.PeriodKey ? state : p.State,
                p.LastArchiveDirection == ArchiveRun.ToArchive))
            .Where(p => !p.Archived)
            .ToList();

        var firstMonths = await FirstMonthsAsync(task.ProjectId, cells, periods, ct).ConfigureAwait(false);

        // Вікна: період задачі — усі прив'язки, що мають у ньому місяць; сусід — лише вікна, які перетинає збір задачі.
        var windows = new List<BindingWindow>();
        foreach (var cell in cells)
        {
            CellWindowSpec spec;
            try
            {
                spec = cell.Binding.Window;
            }
            catch (Exception ex) when (ex is DomainException)
            {
                // Рядок змінено в обхід домену: не тихо інше вікно, а відмова прив'язки (ECR-INT-0422).
                unitFailures.Add($"{cell.Field} (binding {cell.Binding.Id.ToString(CultureInfo.InvariantCulture)}): {FailureReason.Of(ex)}");
                continue;
            }

            if (cell is { OfYearTable: true, Month: null })
            {
                windows.AddRange(WindowsOfYear(cell, spec, task.PeriodKey, periods, firstMonths, zone));
                continue;
            }

            foreach (var period in periods)
            {
                var kept = cell.OfYearTable ? firstMonths.GetValueOrDefault(period.Key / 100) : period.Key;
                if (kept == 0)
                {
                    continue;
                }

                if (CellWindowRule.Resolve(period.Start, period.End, cell.Month, spec, zone) is not { } range)
                {
                    continue;
                }

                if (period.Key == task.PeriodKey || range.Overlaps(task.FromUtc, task.ToUtc))
                {
                    windows.Add(new BindingWindow(cell, period, range, period, kept));
                }
            }
        }

        if (windows.Count == 0)
        {
            return new CellBindingRun(0, unitFailures, false);
        }

        // (3) Екземпляри таблиці в цих періодах у ВСІХ документах проєкту.
        var periodKeys = windows.SelectMany(w => new[] { w.Through.Key, w.Kept }).Distinct().ToList();
        var instances = await (
                from t in db.TableInstances.AsNoTracking().OriginalOnly()
                where t.TableDefId == tableDefId && periodKeys.Contains(t.PeriodKeyValue)
                join d in db.Documents.AsNoTracking() on t.DocumentId equals d.Id
                where d.ProjectId == task.ProjectId
                select new BoundInstance(t.Id, t.DocumentId, t.PeriodKeyValue))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var instancesByPeriod = instances.GroupBy(i => i.PeriodKey).ToDictionary(g => g.Key, g => g.ToList());

        // Згортати варто лише вікна періодів, де є екземпляри.
        windows = [.. windows.Where(w => instancesByPeriod.ContainsKey(w.Through.Key) && instancesByPeriod.ContainsKey(w.Kept))];
        if (windows.Count == 0)
        {
            return new CellBindingRun(0, unitFailures, false);
        }

        // (4) Згортка: одне читання сирих точок на поле, нарізка на вікна в пам'яті.
        var events = new List<CoverageEvent>();
        var folds = await FoldBindingWindowsAsync(
                task, windows.FindAll(w => !IsOfWholeYear(w)), unitFailures, events, ct)
            .ConfigureAwait(false);
        folds.AddRange(await FoldYearCellsAsync(task, windows.FindAll(IsOfWholeYear), unitFailures, events, ct).ConfigureAwait(false));

        // (5)+(6) Значення PI — ЗАВЖДИ, у всі екземпляри; комірки — лише відкриті періоди; закриті — подія раз на період.
        var closedRecorded = false;
        foreach (var closed in folds.Select(f => f.Window.Through).Where(p => p.Closed).DistinctBy(p => p.Key))
        {
            events.Add(new CoverageEvent(
                task.SourceEntityId, new PeriodKey(closed.Key), CollectionCoverage.SkippedPeriodClosed,
                CoverageDetails.PeriodNotOpen(closed.State)));
            closedRecorded |= closed.Key == task.PeriodKey;
        }

        var (applied, _, failure) = await SyncBindingCellsAsync(task, tableDefId, folds, instances, events, waits, startedAt, ct).ConfigureAwait(false);
        if (failure is null && startedAt is { } at)
        {
            Remember(key, at, cells, instances, unitFailures);
        }

        if (events.Count > 0)
        {
            await coverage.RecordManyAsync(events, ct).ConfigureAwait(false);
        }

        return new CellBindingRun(applied, unitFailures, closedRecorded, failure);
    }

    /// <summary>
    /// Згортає вікна прив'язок: на кожне поле — одне читання сирих точок за об'єднаним проміжком усіх його вікон
    /// (усіх періодів), далі кожне вікно — зрізом у пам'яті тим самим <see cref="CollectedFold.FoldMap"/>, що й мапінги.
    /// </summary>
    /// <remarks>
    /// ⛔ Ті самі правила, що в <see cref="AggregateAsync"/>: стеля точок (понад — подія <see cref="PointCeilingStatus"/>,
    /// значення не пишеться), межові точки для згорток за часом (остання ДО вікна й перша НА чи ПІСЛЯ кінця — зі
    /// спільного ряду, а за його межами — двома запитами на поле), змішані одиниці, «очистити» лише за позначкою
    /// видалення, конверсія ПІСЛЯ згортки, неповне покриття й «немає даних» — лише після кінця вікна.
    /// <para>
    /// ⚠ Об'єднаний проміжок довший за стелю (хвилинний тег, вікна двох років) — читання поштучно за вікном: вікно ≤ 366
    /// діб, тож для нього діє та сама стеля, що й для річного мапінгу (D-462).
    /// </para>
    /// </remarks>
    private async Task<List<BindingFold>> FoldBindingWindowsAsync(
        MaterializeTask task,
        List<BindingWindow> windows,
        List<string> unitFailures,
        List<CoverageEvent> events,
        CancellationToken ct)
    {
        var folds = new List<BindingFold>(windows.Count);
        var ceiling = PointCeilingPerField;
        var now = clock?.UtcNow;
        UnitCatalogSnapshot? units = null;

        foreach (var group in windows.GroupBy(w => w.Cell.Field, StringComparer.Ordinal))
        {
            var field = group.Key;
            var fieldWindows = group.ToList();
            var needsTime = fieldWindows.Any(w => CollectedFold.IsTimeFold(w.Cell.Binding.Aggregation));
            var span = new Domain.Entities.Documents.Period.UtcRange(
                fieldWindows.Min(w => w.Range.StartUtc), fieldWindows.Max(w => w.Range.EndUtc));

            var union = await CollectedFold
                .LoadInsideAsync(db, task.SourceEntityId, field, span, needsTime, ceiling + 1, ct)
                .ConfigureAwait(false);
            var shared = union.Count <= ceiling;

            var outer = shared && needsTime
                ? await CollectedFold.LoadBoundsAsync(db, task.SourceEntityId, field, span, ct).ConfigureAwait(false)
                : default;

            List<(DateTime From, DateTime To)>? removals = null;
            var ceilingReported = false;

            foreach (var window in fieldWindows)
            {
                var range = window.Range;
                List<CollectedFold.PointRow> inside;
                CollectedFold.Bounds bounds;

                if (shared)
                {
                    inside = Slice(union, range);
                    bounds = needsTime ? EdgesOf(union, range, outer) : default;
                }
                else
                {
                    inside = await CollectedFold
                        .LoadInsideAsync(db, task.SourceEntityId, field, range, needsTime, ceiling + 1, ct)
                        .ConfigureAwait(false);
                    if (inside.Count > ceiling)
                    {
                        if (!ceilingReported)
                        {
                            events.Add(new CoverageEvent(
                                task.SourceEntityId, new PeriodKey(window.Period.Key), PointCeilingStatus,
                                CoverageDetails.PointCeiling(field, ceiling)));
                            ceilingReported = true;
                        }

                        continue;
                    }

                    bounds = needsTime
                        ? await CollectedFold.LoadBoundsAsync(db, task.SourceEntityId, field, range, ct).ConfigureAwait(false)
                        : default;
                }

                var binding = window.Cell.Binding;
                var kind = binding.Aggregation;

                // Згортка точок (не за часом) бачить лише точки з числом — як мапінг без згортки за часом у групі.
                if (!CollectedFold.IsTimeFold(kind) && needsTime)
                {
                    inside = [.. inside.Where(p => p.Value is not null)];
                }

                if (CollectedFold.IsTimeFold(kind) && CollectedFold.HasForeignEdge(bounds, window.Cell.SourceUnitId))
                {
                    units ??= await new UnitCatalog(db).GetAsync(ct).ConfigureAwait(false);
                }

                // ✎ Аудит 31.10 (G4): «очистити» — лише якщо точки вікна справді видаляли; позначки — один запит на поле.
                var removed = false;
                if (inside.Count == 0)
                {
                    removals ??= await RemovalsAsync(task.SourceEntityId, field, span, ct).ConfigureAwait(false);
                    removed = removals.Any(r => r.From < range.EndUtc && r.To > range.StartUtc);
                }

                var label = LabelOf(window.Cell);
                var outcome = CollectedFold.FoldMap(kind, binding.IsStep, window.Cell.SourceUnitId, inside, bounds, range, units, removed);
                var ended = now is { } at && at >= range.EndUtc;
                var count = inside.Count(p => p.Value is not null);
                var periodKey = new PeriodKey(window.Period.Key);

                switch (outcome.Kind)
                {
                    case FoldOutcomeKind.MixedUnits:
                        unitFailures.Add($"{label}: {MixedSourceUnitsReason}");
                        continue;

                    case FoldOutcomeKind.Clear:
                        folds.Add(new BindingFold(window, null, null, 0, Write: true));
                        continue;
                }

                if (outcome.Folded is not { } folded)
                {
                    // «Немає даних»: значення PI — порожнє, комірку не чіпаємо (HSE301 §4.1: «даних не було» ≠ 0).
                    if (ended)
                    {
                        events.Add(new CoverageEvent(
                            task.SourceEntityId, periodKey, CollectionCoverage.SkippedNoData,
                            CoverageDetails.NoData(label, binding.EntityFieldMapId)));
                    }

                    folds.Add(new BindingFold(window, null, null, count, Write: false));
                    continue;
                }

                if (ended && outcome.PercentGood is { } good && good < MinPercentGood)
                {
                    events.Add(new CoverageEvent(
                        task.SourceEntityId, periodKey, CollectionCoverage.PartialCoverage,
                        CoverageDetails.PartialCoverage(label, binding.EntityFieldMapId, good, MinPercentGood)));
                }

                units ??= CollectedFold.NeedsCatalog(kind, window.Cell.SourceUnitId, window.Cell.TargetUnitId)
                    ? await new UnitCatalog(db).GetAsync(ct).ConfigureAwait(false)
                    : null;

                var (storable, failure) = CollectedFold.ToStorable(
                    kind, folded, window.Cell.SourceUnitId, window.Cell.TargetUnitId, units);
                if (failure is not null || storable is not { } value)
                {
                    unitFailures.Add($"{label}: {failure}");
                    continue;
                }

                var percent = outcome.PercentGood is { } share
                    ? Math.Clamp(decimal.Round(share, 2, MidpointRounding.AwayFromZero), 0m, 100m)
                    : (decimal?)null;
                folds.Add(new BindingFold(window, value, percent, count, Write: true));
            }
        }

        return folds;
    }

    /// <summary>How a failure or an event names the binding.</summary>
    private static string LabelOf(BoundCell cell) => $"{cell.Field} (binding {cell.Binding.Id.ToString(CultureInfo.InvariantCulture)})";

    /// <summary>Точки ряду у вікні <c>[початок, кінець)</c> — ряд за зростанням часу, пошук меж двійковий.</summary>
    private static List<CollectedFold.PointRow> Slice(
        List<CollectedFold.PointRow> series, Domain.Entities.Documents.Period.UtcRange range)
    {
        var from = FirstAtOrAfter(series, range.StartUtc);
        var to = FirstAtOrAfter(series, range.EndUtc);
        return to > from ? series.GetRange(from, to - from) : [];
    }

    /// <summary>
    /// Межові точки вікна зі спільного ряду: остання ДО початку й перша НА чи ПІСЛЯ кінця; за межами ряду — межові
    /// точки всього проміжку (<see cref="CollectedFold.LoadBoundsAsync"/>). Той самий результат, що окремий запит на вікно.
    /// </summary>
    private static CollectedFold.Bounds EdgesOf(
        List<CollectedFold.PointRow> series,
        Domain.Entities.Documents.Period.UtcRange range,
        CollectedFold.Bounds outer)
    {
        var start = FirstAtOrAfter(series, range.StartUtc);
        var end = FirstAtOrAfter(series, range.EndUtc);
        return new CollectedFold.Bounds(
            start > 0 ? series[start - 1] : outer.Before,
            end < series.Count ? series[end] : outer.After);
    }

    /// <summary>Індекс першої точки з часом ≥ <paramref name="at"/> (або довжина ряду).</summary>
    private static int FirstAtOrAfter(List<CollectedFold.PointRow> series, DateTime at)
    {
        var lo = 0;
        var hi = series.Count;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) / 2);
            if (series[mid].Timestamp < at)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    /// <summary>Проміжки, за які видаляли зниклі в джерелі точки поля (позначки <c>PointsRemoved</c>), — одним запитом.</summary>
    private async Task<List<(DateTime From, DateTime To)>> RemovalsAsync(
        int sourceEntityId, string field, Domain.Entities.Documents.Period.UtcRange span, CancellationToken ct)
    {
        var rows = await db.CollectionCoverages
            .AsNoTracking()
            .Where(c => c.SourceEntityId == sourceEntityId
                        && c.Status == CollectionCoverage.PointsRemoved
                        && c.PeriodKey == null
                        && c.Details == field
                        && c.CoveredFrom < span.EndUtc
                        && c.CoveredTo > span.StartUtc)
            .Select(c => new { c.CoveredFrom, c.CoveredTo })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. rows.Select(r => (r.CoveredFrom, r.CoveredTo))];
    }

    /// <summary>
    /// Значення PI згорток — у всі екземпляри їхніх періодів, і запис комірок відкритих періодів: одна команда
    /// <see cref="SyncCellsSql"/> на прогін, патчер — лише для екземплярів, де значення комірки справді інше.
    /// </summary>
    /// <returns>Скільки комірок записано, і документи, яких записати не вдалося.</returns>
    /// <remarks>
    /// ⛔ Запис у комірки — тим самим <c>ICellPatcher</c> (D-118: власного шляху в комірки немає): ця команда лише
    /// пише значення PI у свою таблицю й ВИБИРАЄ, кого кликати.
    /// </remarks>
    private async Task<WriteOutcome> SyncBindingCellsAsync(
        MaterializeTask task,
        int tableDefId,
        List<BindingFold> folds,
        List<BoundInstance> instances,
        List<CoverageEvent> events,
        bool waits,
        DateTime? readAt,
        CancellationToken ct)
    {
        var foldsJson = new SqlParameter("@folds", SqlDbType.NVarChar, -1)
        {
            Value = JsonSerializer.Serialize(folds.Select(f => new
            {
                k = f.Window.Kept,
                b = f.Window.Cell.Binding.Id,
                v = f.Value,
                g = f.PercentGood,
                n = f.PointCount,
                s = Iso(f.Window.Range.StartUtc),
                e = Iso(f.Window.Range.EndUtc),
                y = IsOfWholeYear(f.Window),
            })),
        };

        // Комірки до запису: згортки з числом чи очищенням у відкритих періодах; число — вже в масштабі колонки.
        var planned = folds.Where(f => f.Write && f.Window.Through.Writable).ToList();
        var byKey = planned.ToDictionary(f => (Period: f.Window.Kept, Binding: f.Window.Cell.Binding.Id));
        var cellsJson = new SqlParameter("@cells", SqlDbType.NVarChar, -1)
        {
            Value = JsonSerializer.Serialize(planned.Select(f => new
            {
                k = f.Window.Kept,
                b = f.Window.Cell.Binding.Id,
                r = f.Window.Cell.Binding.RowKey,
                c = f.Window.Cell.Binding.ColumnDefId,
                v = f.Value is { } number
                    ? IntegrationValueScale.Round(number, f.Window.Cell.DataType, f.Window.Cell.Scale)
                    : (decimal?)null,
                y = IsOfWholeYear(f.Window) ? Iso(f.Window.Range.StartUtc) : null,
            })),
        };

        // Без годинника (пряме конструювання в старих тестах) — час бази (`SYSUTCDATETIME()` у MERGE), не DateTime.UtcNow.
        var foldedAt = new SqlParameter("@now", SqlDbType.DateTime2) { Value = clock is null ? DBNull.Value : clock.UtcNow };
        var started = new SqlParameter("@readAt", SqlDbType.DateTime2) { Value = (object?)readAt ?? DBNull.Value };
        var table = new SqlParameter("@tableDef", SqlDbType.Int) { Value = tableDefId };
        var project = new SqlParameter("@project", SqlDbType.Int) { Value = task.ProjectId };
        var allVersions = new SqlParameter("@allVersions", SqlDbType.Bit) { Value = monthRouter?.AllVersions ?? false };
        var reason = new SqlParameter("@reason", SqlDbType.NVarChar, 1000) { Value = CreateCellBindingsHandler.ManualReason };

        var rows = await db.Database
            .SqlQueryRaw<BindingCellToWrite>(SyncCellsSql, foldsJson, cellsJson, foldedAt, started, table, project, allVersions, reason)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var instanceById = instances.ToDictionary(i => i.Id);
        var instanceOf = instances.ToDictionary(i => (i.DocumentId, i.PeriodKey));
        var source = await SourceCodeAsync(task.SourceEntityId, ct).ConfigureAwait(false);
        var toWrite = new List<(BoundInstance Instance, long KeptIn, IntegrationCellValue Cell)>();
        var ofLaterMonth = new List<(long KeptIn, string RowKey, int ColumnDefId)>();
        foreach (var row in rows)
        {
            // Екземпляр, що з'явився після кроку (3), — наступним прогоном (значення PI йому вже записано).
            if (!instanceById.TryGetValue(row.TableInstanceId, out var instance)
                || !byKey.TryGetValue((row.PeriodKey, row.BindingId), out var fold))
            {
                continue;
            }

            var cell = fold.Window.Cell;
            if (row.Superseded)
            {
                ofLaterMonth.Add((instance.Id, cell.Binding.RowKey.ToUpperInvariant(), cell.Binding.ColumnDefId));
                continue;
            }

            if (row.Overridden)
            {
                // ⛔ Ручне значення замість PI (D-461/D-603): комірку не пишемо. Подія — лише коли PI справді змінився
                // (рядок і повертається лише тоді): щопрогонний рядок на кожну позначену комірку тисяч документів був
                // би шумом, а не інформацією.
                events.Add(new CoverageEvent(
                    task.SourceEntityId, new PeriodKey(instance.PeriodKey), CollectionCoverage.ConflictKeptManual,
                    CoverageDetails.KeptManual(cell.Address)));
                continue;
            }

            // The document has no table of the month the cell is written from: the job of that month writes it when the month is there.
            if (!instanceOf.TryGetValue((instance.DocumentId, fold.Window.Through.Key), out var writer))
            {
                continue;
            }

            toWrite.Add((writer, instance.Id, new IntegrationCellValue(cell.Binding.RowKey, cell.Binding.ColumnDefId, fold.Value, Governed: true)
            {
                Waiting = new WaitingValueSource(WaitingValueOrigin.Collection, task.SourceEntityId, cell.Binding.EntityFieldMapId, _mark),
                Source = source,
                OwnMonth = cell is { OfYearTable: true, Month: not null },
                YearWindow = IsOfWholeYear(fold.Window) ? (cell.Binding.Id, fold.Window.Range.StartUtc) : null,
            }));
        }

        if (waits)
        {
            await SettleBindingsAsync(
                    task, tableDefId, folds,
                    [.. toWrite.Select(w => (w.KeptIn, w.Cell.RowKey.ToUpperInvariant(), w.Cell.ColumnDefId)), .. ofLaterMonth],
                    ct)
                .ConfigureAwait(false);
        }

        // Cells that are already right come back from the synchronisation as nothing at all, not as an empty write.
        var written = toWrite.Select(w => w.Instance.Id).ToHashSet();
        var periodsToWrite = planned.Select(p => p.Window.Through.Key).ToHashSet();
        var untouched = instances.Where(i => periodsToWrite.Contains(i.PeriodKey) && !written.Contains(i.Id));

        return await WriteInstancesAsync(
                task, [.. toWrite.GroupBy(w => w.Instance, w => w.Cell).Select(g => new InstanceCells(g.Key, [.. g]))], ct,
                [.. untouched.Select(i => new CalculationTarget(i.DocumentId, new PeriodKey(i.PeriodKey)))])
            .ConfigureAwait(false);
    }

    /// <summary>The cells to be written into one table instance.</summary>
    private sealed record InstanceCells(BoundInstance Instance, IReadOnlyList<IntegrationCellValue> Cells);

    /// <summary>What came out of a write into many documents.</summary>
    /// <param name="Applied">Cells written.</param>
    /// <param name="Kept">Cells kept because a person edited them.</param>
    /// <param name="Failure">What the job has to fail with at its end; the other documents are written all the same.</param>
    private sealed record WriteOutcome(int Applied, int Kept, Exception? Failure);

    /// <summary>Writes the cells of many table instances in batches - the only loop of the job over the documents.</summary>
    /// <param name="task">The job.</param>
    /// <param name="writes">The instances and their cells.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="untouched">Documents of the run with nothing to write: their results may still be owed a recalculation.</param>
    /// <remarks>The events of a batch go into the coverage journal with that batch: a later failure does not take them back.</remarks>
    private async Task<WriteOutcome> WriteInstancesAsync(
        MaterializeTask task, IReadOnlyList<InstanceCells> writes, CancellationToken ct,
        IReadOnlyList<CalculationTarget>? untouched = null)
    {
        // ✎ D-118 / D-603 (рішення власника 18.12): екземпляри — пакетами через ПАКЕТНИЙ РЕЖИМ того самого шляху запису
        // (`ICellPatcher.ApplyIntegrationBatchAsync` → `PatchCellsHandler.HandleManyAsync`): наслідок кожного екземпляра
        // той самий, що й поштучно; відмова екземпляра — його наслідок (розбір — той самий `AfterRefusalAsync`).
        var applied = 0;
        var kept = 0;
        var failed = new List<(BoundInstance Instance, Exception Error)>();
        Exception? enqueueFailure = null;
        var unchanged = new List<CalculationTarget>(untouched ?? []);
        var databaseErrors = 0;
        var perBatch = Math.Clamp(
            MaxCellsPerBatch / Math.Max(1, writes.Select(w => w.Cells.Count).DefaultIfEmpty().Max()), 1, WriteBatchSize);
        foreach (var chunk in writes.Chunk(perBatch))
        {
            if (databaseErrors >= DatabaseErrorsInARow)
            {
                var last = failed[^1].Error;
                failed.AddRange(chunk.Select(w => (w.Instance, last)));
                continue;
            }

            (var outcomes, databaseErrors, var known) = await ApplyBatchAsync(chunk, databaseErrors, ct).ConfigureAwait(false);

            var events = new List<CoverageEvent>();
            var recalculate = new List<CalculationTarget>();
            System.Runtime.ExceptionServices.ExceptionDispatchInfo? cancelled = null;
            for (var i = 0; i < chunk.Length; i++)
            {
                var instance = chunk[i].Instance;
                var periodKey = new PeriodKey(instance.PeriodKey);
                var outcome = outcomes[i];

                IntegrationWriteResult written;
                List<RejectedCell> rejected;
                if (outcome.Refusal is null)
                {
                    (written, rejected) = (outcome.Written!, []);
                }
                else if (IsRefusalOfCells(outcome.Refusal))
                {
                    try
                    {
                        (written, rejected) = await AfterRefusalAsync(
                                task with { DocumentId = instance.DocumentId, TableInstanceId = instance.Id },
                                periodKey,
                                chunk[i].Cells,
                                outcome.Refusal,
                                ct)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
                    {
                        known = false;
                        cancelled = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                        break;
                    }
                    catch (Exception ex)
                    {
                        known = false; // some of its cells may be written
                        failed.Add((instance, ex));
                        continue;
                    }
                }
                else
                {
                    // Not a verdict about the data: the job fails at its end, the other documents are written first.
                    failed.Add((instance, outcome.Refusal));
                    continue;
                }

                if (written.KeptManual.Count > 0)
                {
                    events.Add(new CoverageEvent(
                        task.SourceEntityId, periodKey, CollectionCoverage.ConflictKeptManual, CoverageDetails.KeptManual(written.KeptManual)));
                }

                events.AddRange((written.WriteConflicts ?? []).Select(cell => new CoverageEvent(
                    task.SourceEntityId, periodKey, CollectionCoverage.SkippedWriteConflict, CoverageDetails.WriteConflict(cell))));
                events.AddRange((written.AwaitingConfirmation ?? []).Select(cell => new CoverageEvent(
                    task.SourceEntityId, periodKey, CollectionCoverage.SkippedNeedsConfirmation, CoverageDetails.NeedsConfirmation(cell))));
                events.AddRange((written.SkippedClosedPeriod ?? []).Select(cell => new CoverageEvent(
                    task.SourceEntityId, periodKey, CollectionCoverage.SkippedPeriodClosed, CoverageDetails.OwnerPeriodClosed(cell))));
                events.AddRange((written.SkippedApprovedMonth ?? []).Select(skip => new CoverageEvent(
                    task.SourceEntityId, periodKey, CollectionCoverage.SkippedWriteConflict, CoverageDetails.ApprovedMonth(skip))));
                events.AddRange(rejected.Select(cell => new CoverageEvent(
                    task.SourceEntityId, periodKey, CollectionCoverage.SkippedWriteConflict, CoverageDetails.CellRejected(cell.Cell, cell.Code))));

                applied += written.Applied;
                if (written.WriteConflicts is { Count: > 0 })
                {
                    _conflicts = true;
                    _busy.Add(instance.Id);
                }
                else if (written.Applied < chunk[i].Cells.Count)
                {
                    _refused[instance.Id] = [.. chunk[i].Cells.Select(c => (c.RowKey, c.ColumnDefId))];
                }

                kept += written.KeptManual.Count;

                // ⛔ HSE301 A4: new numbers are a recalculation of the document for the period; the queue merges repeats.
                if (written.Applied > 0)
                {
                    recalculate.Add(new CalculationTarget(instance.DocumentId, periodKey));
                }
                else
                {
                    unchanged.Add(new CalculationTarget(instance.DocumentId, periodKey));
                }
            }

            // ✎ integ-calc-trigger-batch (D-118): one call per batch of writes, not per document. When it fails, the next run
            // finds the cells unchanged and asks by the journal (RequestOwedAsync).
            // Every write of the batch has stored an intent in its own transaction. It is closed only when this call has succeeded
            // for everything that may have been written; otherwise it stays: submit and approval wait, and the dispatcher queues it.
            var queued = known && (recalculate.Count == 0 || recalculation is not null);
            if (recalculate.Count > 0 && recalculation is not null)
            {
                try
                {
                    await recalculation
                        .RequestManyAsync(recalculate, CascadeOrigins.System, cancelled is null ? ct : CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (cancelled is not null || !ct.IsCancellationRequested)
                {
                    LogRecalculationAfterFailure(_logger, ex, recalculate.Count);
                    enqueueFailure ??= ex;
                    queued = false;
                }
            }

            if (queued)
            {
                await patcher.RecalculationQueuedAsync(ct).ConfigureAwait(false);
            }
            else
            {
                patcher.LeaveRecalculationToDispatcher();
            }

            if (events.Count > 0)
            {
                await coverage.RecordManyAsync(events, cancelled is null ? ct : CancellationToken.None).ConfigureAwait(false);
            }

            cancelled?.Throw();
        }

        try
        {
            await RequestOwedAsync(task.ProjectId, unchanged, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogRecalculationAfterFailure(_logger, ex, unchanged.Count);
            enqueueFailure ??= ex;
        }

        return new WriteOutcome(
            applied, kept, failed.Count == 0 ? enqueueFailure : await NotWrittenAsync(task, failed, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Asks again for documents whose cells were already right, but whose result is older than the collected values: the run
    /// that wrote them could not ask (the queue refused, the process ended between the two).
    /// </summary>
    /// <remarks>
    /// By the journal of changes, not by a mark of this run: it also finds what a run left that was given up. A document never
    /// calculated has no result that could look current, and is not asked for on every run. One command for all of them.
    /// ⛔ Both hints: without them the plan read the whole table of runs for every document and walked the journal by time.
    /// Measured on a copy (5.9 million journal rows): 200 documents 280,000 pages, with the hints 3,900; 624 - 12,000.
    /// </remarks>
    private async Task RequestOwedAsync(int projectId, List<CalculationTarget> unchanged, CancellationToken ct)
    {
        if (recalculation is null || unchanged.Count == 0)
        {
            return;
        }

        var pairs = JsonSerializer.Serialize(unchanged.Distinct().Select(t => new { d = t.DocumentId, k = t.PeriodKey.Value }));
        var owed = await db.Database
            .SqlQuery<OwedRecalculation>($"""
                SELECT j.DocumentId, j.PeriodKey
                  FROM OPENJSON({pairs}) WITH (DocumentId bigint '$.d', PeriodKey int '$.k') AS j
                 CROSS APPLY (SELECT MAX(r.StartedAt) AS StartedAt
                                FROM calc.CalculationRun AS r WITH (FORCESEEK(UX_CalculationRun_Current (ProjectId, PeriodKey)))
                               WHERE r.Status = N'Current'
                                 AND r.ProjectId = {projectId}
                                 AND r.PeriodKey = j.PeriodKey
                                 AND (r.DocumentId = j.DocumentId
                                      OR (r.DocumentId IS NULL
                                          AND EXISTS (SELECT 1
                                                        FROM calc.CalculationResult AS c
                                                       WHERE c.PeriodKey = j.PeriodKey
                                                         AND c.DocumentId = j.DocumentId
                                                         AND c.CalculationRunId = r.Id)))) AS run
                 WHERE run.StartedAt IS NOT NULL
                   AND EXISTS (SELECT 1
                                 FROM aud.CellChange AS a WITH (FORCESEEK, INDEX(IX_CellChange_DocPeriodChanged))
                                WHERE a.DocumentId = j.DocumentId
                                  AND a.PeriodKey = j.PeriodKey
                                  AND a.ChangedAt > run.StartedAt
                                  AND a.Origin = {Application.Documents.CellChangeOrigins.Integration})
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (owed.Count > 0)
        {
            await recalculation
                .RequestManyAsync([.. owed.Select(o => new CalculationTarget(o.DocumentId, new PeriodKey(o.PeriodKey)))], CascadeOrigins.System, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>A document and period whose result is older than its collected values.</summary>
    internal sealed record OwedRecalculation(long DocumentId, int PeriodKey);

    /// <summary>
    /// The failure of the job when some documents could not be written, and the same in the coverage journal: which documents,
    /// by the key people know them by.
    /// </summary>
    private async Task<DocumentsNotWrittenException> NotWrittenAsync(
        MaterializeTask task, List<(BoundInstance Instance, Exception Error)> failed, CancellationToken ct)
    {
        foreach (var (instance, error) in failed)
        {
            LogInstanceFailed(_logger, error, task.SourceEntityId, instance.DocumentId, instance.PeriodKey);
        }

        // What a failed write left in the context must not be saved together with the journal.
        db.ChangeTracker.Clear();
        var named = failed
            .GroupBy(f => f.Instance.PeriodKey)
            .SelectMany(g => g.Select(f => f.Instance.DocumentId).Distinct().Take(DocumentsNotWrittenException.Named))
            .Distinct()
            .ToList();
        var keys = new Dictionary<long, string>();
        try
        {
            keys = await db.Documents.AsNoTracking()
                .Where(d => named.Contains(d.Id))
                .ToDictionaryAsync(d => d.Id, d => d.BusinessKey, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (SafeErrorText.IsDatabaseError(ex))
        {
            // The database is gone: the numbers alone still name the documents.
            LogNamesNotRead(_logger, ex, task.SourceEntityId);
        }

        var failure = Describe(failed);
        try
        {
            await coverage
                .RecordManyAsync(
                    [.. failed.GroupBy(f => f.Instance.PeriodKey).Select(g => new CoverageEvent(
                        task.SourceEntityId, new PeriodKey(g.Key), CollectionCoverage.SkippedWriteConflict,
                        CoverageDetails.DocumentsNotWritten(Describe([.. g]))))],
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (SafeErrorText.IsDatabaseError(ex))
        {
            LogNamesNotRead(_logger, ex, task.SourceEntityId);
        }

        return failure;

        DocumentsNotWrittenException Describe(List<(BoundInstance Instance, Exception Error)> of)
            => new(
                [.. of.Select(f => f.Instance.DocumentId).Distinct().Select(id => keys.TryGetValue(id, out var key)
                    ? string.Create(CultureInfo.InvariantCulture, $"{key} ({id})")
                    : id.ToString(CultureInfo.InvariantCulture))],
                of.ConvertAll(f => f.Error));
    }

    /// <summary>
    /// One batch of instances; when the batch as a whole fails (a timeout, a deadlock), the same instances one by one, so that
    /// one document does not take the others with it.
    /// </summary>
    /// <remarks>
    /// ⛔ Only a lost connection or a timeout counts towards <see cref="DatabaseErrorsInARow"/>, after which the rest is not
    /// tried: the order of the documents is the same in every run, so three broken neighbours counted by any error would have
    /// kept the documents after them from ever being written.
    /// </remarks>
    private async Task<(IReadOnlyList<IntegrationBatchOutcome> Outcomes, int DatabaseErrors, bool Known)> ApplyBatchAsync(
        InstanceCells[] chunk, int databaseErrors, CancellationToken ct)
    {
        try
        {
            return (await patcher.ApplyIntegrationBatchAsync([.. chunk.Select(Write)], ct).ConfigureAwait(false), 0, true);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogBatchFailed(_logger, ex, chunk.Length);
        }

        var outcomes = new List<IntegrationBatchOutcome>(chunk.Length);
        foreach (var one in chunk)
        {
            if (databaseErrors >= DatabaseErrorsInARow)
            {
                outcomes.Add(new IntegrationBatchOutcome(null, outcomes[^1].Refusal));
                continue;
            }

            // What the failed write left in the context must not be saved together with this document.
            db.ChangeTracker.Clear();
            try
            {
                outcomes.Add((await patcher.ApplyIntegrationBatchAsync([Write(one)], ct).ConfigureAwait(false))[0]);
                databaseErrors = 0;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                outcomes.Add(new IntegrationBatchOutcome(null, ex));
                databaseErrors = IsDatabaseAway(ex) ? databaseErrors + 1 : 0;
            }
        }

        // A write that failed with the connection may have been committed all the same.
        return (outcomes, databaseErrors, false);

        static IntegrationInstanceWrite Write(InstanceCells w)
            => new(w.Instance.DocumentId, w.Instance.Id, new PeriodKey(w.Instance.PeriodKey), w.Cells);
    }

    /// <summary>A lost connection or a timeout of the database, not an answer about the data.</summary>
    private static bool IsDatabaseAway(Exception error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is TimeoutException
                || (current is SqlException sql && (sql.Class >= 20 || DatabaseAwayNumbers.Contains(sql.Number))))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Timeout (-2), broken or refused connection, database not available.</summary>
    private static readonly HashSet<int> DatabaseAwayNumbers = [-2, -1, 2, 53, 64, 121, 233, 4060, 10053, 10054, 10060, 10061];

    /// <summary>Lost connections or timeouts one after another that mean the database is gone.</summary>
    private const int DatabaseErrorsInARow = 3;

    /// <summary>
    /// Cells in one write transaction: a table with many mapped cells takes fewer instances per batch. The locks of all its sheets are held
    /// until the commit, and a cell takes about half a millisecond (runner of GitHub, 24.12): 1,000 cells of 50 documents 0.4 s, 20,000
    /// cells 9.8 s. A person who saves in a row that is being written, or submits such a sheet, waits that long.
    /// </summary>
    internal const int MaxCellsPerBatch = 1_000;

    /// <summary>Table instances in one write transaction (D-29: short ones); 200 documents with two cells each hold their locks for 0.3 s.</summary>
    internal const int DefaultWriteBatchSize = 200;

    /// <summary>The same for this job; a test takes a smaller one.</summary>
    internal int WriteBatchSize { get; set; } = DefaultWriteBatchSize;

    /// <summary>Мітка часу для <c>OPENJSON … datetime2</c>: ISO без суфікса зони (межі й так UTC).</summary>
    private static string Iso(DateTime utc) => utc.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture);
}
