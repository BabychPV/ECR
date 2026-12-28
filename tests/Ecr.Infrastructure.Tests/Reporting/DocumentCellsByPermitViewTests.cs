// tests/Ecr.Infrastructure.Tests/Reporting/DocumentCellsByPermitViewTests.cs
using System.Globalization;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// (j5), human 08.11 «a permit changes mid-month: the user splits the month»: <c>rpt.v_DocumentCellsByPermit</c> credits every
/// numeric cell to its OWNING permit — a split month gives one row per part (the parts replace the cell), any other cell one
/// row credited to the permit in force on the LAST day of its month (base permit cell + <c>doc.PermitSegment</c>); a table
/// without a row permit column uses the header permit field the same way. Checked on the DEPLOYED view (live SQL Server).
/// </summary>
/// <remarks>
/// Mutations (red proofs): (1) in the view force <c>IsSplit</c> to 0 — the split month gives one row of 12 for B instead of
/// 5.5 (A) + 6.5 (B); (2) resolve the permit on the FIRST day of the month instead of the last (<c>AsOf = MonthStart</c>) — the
/// calculated May cell is credited to A instead of B.
/// </remarks>
[Collection("SqlServer")]
public sealed partial class DocumentCellsByPermitViewTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc);
    private const int Period = 202601;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "ACC-1108-j5")]
    public async Task Комірки_зараховано_дозволу_власнику_поділений_місяць_частинами_решта_дозволом_останнього_дня()
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var kit = await BuildAsync(tag);
        long a = kit.A, b = kit.B;

        // T (row permit column): R1 base A, B from 15.03; March 12 split 5.5 (A) + 6.5 (B); Feb 4 (A); Apr 7 (B).
        var r1 = await RowAsync(kit, kit.T, "R1", 1);
        await CellAsync(kit.T, r1, kit.Col["PERMIT"], permit: a);
        await CellAsync(kit.T, r1, kit.Col["M02"], 4m);
        await CellAsync(kit.T, r1, kit.Col["M03"], 12m);
        await CellAsync(kit.T, r1, kit.Col["M04"], 7m);
        await SegmentAsync(kit, kit.T, "R1", new DateOnly(2026, 3, 15), b);
        await PartsAsync(kit, kit.T, "R1", kit.Col["M03"], 202603,
            (a, new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 14), 5.5m), (b, new DateOnly(2026, 3, 15), new DateOnly(2026, 3, 31), 6.5m));

        // R2: no history — its permit cell value.
        var r2 = await RowAsync(kit, kit.T, "R2", 2);
        await CellAsync(kit.T, r2, kit.Col["PERMIT"], permit: a);
        await CellAsync(kit.T, r2, kit.Col["M03"], 2m);

        // R3: B from 10.05; May is CALCULATED (never split) — credited to the permit in force on 31.05 (B).
        var r3 = await RowAsync(kit, kit.T, "R3", 3);
        await CellAsync(kit.T, r3, kit.Col["PERMIT"], permit: a);
        await CellAsync(kit.T, r3, kit.Col["M05"], 9m, calculated: true);
        await SegmentAsync(kit, kit.T, "R3", new DateOnly(2026, 5, 10), b);

        // R4: B from 20.04; April only partly split (part 2 has no value) — not split: the cell whole, B (in force on 30.04).
        var r4 = await RowAsync(kit, kit.T, "R4", 4);
        await CellAsync(kit.T, r4, kit.Col["PERMIT"], permit: a);
        await CellAsync(kit.T, r4, kit.Col["M04"], 10m);
        await SegmentAsync(kit, kit.T, "R4", new DateOnly(2026, 4, 20), b);
        await PartsAsync(kit, kit.T, "R4", kit.Col["M04"], 202604,
            (a, new DateOnly(2026, 4, 1), new DateOnly(2026, 4, 19), 3m), (b, new DateOnly(2026, 4, 20), new DateOnly(2026, 4, 30), null));

        // H (no row permit column): header permit A, header segment B from 10.03 — March 8 (B), February 1 (A).
        var h1 = await RowAsync(kit, kit.H, "H1", 1);
        await CellAsync(kit.H, h1, kit.Col["H.M02"], 1m);
        await CellAsync(kit.H, h1, kit.Col["H.M03"], 8m);
        await using (var db = sql.CreateContext())
        {
            db.DocumentHeaderValues.Add(new DocumentHeaderValue(kit.DocumentId, kit.HeaderField, new DocumentHeaderValueData { ValueRegistryEntryId = a }));
            db.PermitSegments.Add(PermitSegment.ForHeader(kit.DocumentId, kit.HeaderField, new DateOnly(2026, 3, 10), b, kit.UserId, Now));
            await db.SaveChangesAsync();
        }

        var rows = (await QueryAsync(
                "SELECT TableCode, RowKey, ColumnCode, PermitId, PermitSource, IsPart, PartNo, ValueNumeric, DayFrom, DayTo, PermitCode "
                + $"FROM rpt.v_DocumentCellsByPermit WHERE DocumentId = {kit.DocumentId} ORDER BY TableCode, RowKey, ColumnCode, PartNo"))
            .Select(r => (
                Table: (string)r[0]!, Row: (string)r[1]!, Col: (string)r[2]!, Permit: Convert.ToInt64(r[3], CultureInfo.InvariantCulture),
                Source: (string)r[4]!, IsPart: (bool)r[5]!, PartNo: r[6] is null ? (int?)null : Convert.ToInt32(r[6], CultureInfo.InvariantCulture),
                Value: (decimal)r[7]!))
            .ToList();

        Assert.Equal(
            [
                ("H", "H1", "M02", a, "header", false, (int?)null, 1m),
                ("H", "H1", "M03", b, "header", false, null, 8m),
                ("T", "R1", "M02", a, "row", false, null, 4m),
                ("T", "R1", "M03", a, "row", true, 1, 5.5m),
                ("T", "R1", "M03", b, "row", true, 2, 6.5m),
                ("T", "R1", "M04", b, "row", false, null, 7m),
                ("T", "R2", "M03", a, "row", false, null, 2m),
                ("T", "R3", "M05", b, "row", false, null, 9m),
                ("T", "R4", "M04", b, "row", false, null, 10m),
            ],
            rows);

        // Days of the parts and the permit NUMBER as people know it (F13 p220 j5: not the registry code E000…).
        var parts = await QueryAsync(
            $"SELECT DayFrom, DayTo, PermitCode FROM rpt.v_DocumentCellsByPermit WHERE DocumentId = {kit.DocumentId} AND IsPart = 1 ORDER BY PartNo");
        Assert.Equal(
            [(new DateTime(2026, 3, 1), new DateTime(2026, 3, 14), "A"), (new DateTime(2026, 3, 15), new DateTime(2026, 3, 31), "B")],
            parts.Select(p => ((DateTime)p[0]!, (DateTime)p[1]!, (string)p[2]!)).ToList());

        // ⛔ Never doubled: per cell, the sum of the rows = the cell value of rpt.v_DocumentCells.
        var mismatches = await QueryAsync(
            $"""
            SELECT c.TableCode, c.RowKey, c.ColumnCode
              FROM rpt.v_DocumentCells AS c
              LEFT JOIN (SELECT RowId, ColumnCode, SUM(ValueNumeric) AS Total
                           FROM rpt.v_DocumentCellsByPermit WHERE DocumentId = {kit.DocumentId}
                          GROUP BY RowId, ColumnCode) AS p ON p.RowId = c.RowId AND p.ColumnCode = c.ColumnCode
             WHERE c.DocumentId = {kit.DocumentId} AND c.DataType IN (1, 2) AND (p.Total IS NULL OR p.Total <> c.ValueNumeric)
            """);
        Assert.Empty(mismatches);
    }

    /// <summary>
    /// R-1 (аудит 2026-11, рішення PO 11.11): заархівований екземпляр видно у <c>rpt.v_DocumentCellsByPermit</c> тими
    /// самими рядками (дозвіл, значення, частини місяця) з <c>IsArchived = 1</c>; поки екземпляр лежить в обох схемах
    /// (проміжний стан архівації чи повернення) — рівно раз, гарячою копією.
    /// </summary>
    /// <remarks>
    /// ⚠ Архівація ОДНОГО екземпляра імітується копією рядків (період спільний з іншими тестами — процедура з
    /// <c>TRUNCATE</c> партиції тут не годиться); наприкінці рядки з <c>arc.*</c> прибираються. Без архівної гілки вʼюхи
    /// після видалення гарячих рядків — 0 рядків; без умови «де лежить місяць» у стані «обидві схеми» рядків удвічі більше.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "R-1")]
    public async Task Заархівований_екземпляр_видно_з_IsArchived_і_без_дублів()
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var kit = await BuildAsync(tag);
        long a = kit.A, b = kit.B;

        // R1: базовий A, B з 15.03; березень 12 поділено 5.5 (A) + 6.5 (B); лютий 4 (A).
        var r1 = await RowAsync(kit, kit.T, "R1", 1);
        await CellAsync(kit.T, r1, kit.Col["PERMIT"], permit: a);
        await CellAsync(kit.T, r1, kit.Col["M02"], 4m);
        await CellAsync(kit.T, r1, kit.Col["M03"], 12m);
        await SegmentAsync(kit, kit.T, "R1", new DateOnly(2026, 3, 15), b);
        await PartsAsync(kit, kit.T, "R1", kit.Col["M03"], 202603,
            (a, new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 14), 5.5m), (b, new DateOnly(2026, 3, 15), new DateOnly(2026, 3, 31), 6.5m));

        async Task<List<(string Col, long Permit, bool IsPart, int? PartNo, decimal Value, bool Archived)>> ReadAsync()
            => (await QueryAsync(
                    "SELECT ColumnCode, PermitId, IsPart, PartNo, ValueNumeric, IsArchived "
                    + $"FROM rpt.v_DocumentCellsByPermit WHERE DocumentId = {kit.DocumentId} ORDER BY ColumnCode, PartNo"))
                .Select(r => (
                    (string)r[0]!, Convert.ToInt64(r[1], CultureInfo.InvariantCulture), (bool)r[2]!,
                    r[3] is null ? (int?)null : Convert.ToInt32(r[3], CultureInfo.InvariantCulture), (decimal)r[4]!, (bool)r[5]!))
                .ToList();

        List<(string, long, bool, int?, decimal, bool)> Expected(bool archived) =>
        [
            ("M02", a, false, null, 4m, archived),
            ("M03", a, true, 1, 5.5m, archived),
            ("M03", b, true, 2, 6.5m, archived),
        ];

        Assert.Equal(Expected(archived: false), await ReadAsync());

        try
        {
            // Копія в архів тими самими Id (як крок 1 arc.usp_ArchiveYear): екземпляр в ОБОХ схемах — рядки рівно раз, гарячі.
            await CopyToArchiveAsync(kit);
            Assert.Equal(Expected(archived: false), await ReadAsync());

            // Гарячих рядків більше немає (як після TRUNCATE партицій) — ті самі рядки з архіву.
            await RemoveLiveAsync(kit);
            Assert.Equal(Expected(archived: true), await ReadAsync());
        }
        finally
        {
            // Архівні рядки цього тесту не мають лишатися тестам архіву/повернення (ті рахують партицію цілком).
            await RemoveArchivedAsync(kit);
        }
    }

    /// <summary>
    /// Q-17 month routing: the March cell of R5 lives in ANOTHER instance of the year (period 202602) whose row has no permit
    /// cell — the base permit comes from the same RowKey in the 202601 instance; B is in force only from 15.03, so the routed
    /// February value is the base permit A (only the fallback can find it).
    /// Red without the fallback: the routed cell had no owning permit (no row / null PermitId).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "ACC-1108-j5")]
    public async Task Routed_month_cell_takes_the_base_permit_from_the_same_row_key_in_another_instance_of_the_year()
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var kit = await BuildAsync(tag);

        var anchor = await RowAsync(kit, kit.T, "R5", 5);
        await CellAsync(kit.T, anchor, kit.Col["PERMIT"], permit: kit.A);
        await SegmentAsync(kit, kit.T, "R5", new DateOnly(2026, 3, 15), kit.B);

        // The owner instance of period 202602 (another month of the same year) holds the routed March value.
        const int owner = 202602;
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        long ownerRow;
        await using (var db = sql.CreateContext())
        {
            var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
            db.TableInstances.Add(new TableInstance(new PeriodKey(owner), instanceId, kit.DocumentId, kit.T, Now));
            ownerRow = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
            db.TableRows.Add(new TableRow(new PeriodKey(owner), ownerRow, instanceId, RowKey.Create("R5"), 5, Now));
            await db.SaveChangesAsync();
        }

        await using (var connection = new SqlConnection(sql.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                "INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated) "
                + $"VALUES ({owner}, {ownerRow}, {kit.Col["M02"]}, {kit.T}, 3, 0)";
            await command.ExecuteNonQueryAsync();
        }

        var rows = await QueryAsync(
            "SELECT PermitId, ValueNumeric FROM rpt.v_DocumentCellsByPermit "
            + $"WHERE DocumentId = {kit.DocumentId} AND RowKey = N'R5' AND ColumnCode = N'M02'");
        var row = Assert.Single(rows);
        Assert.NotNull(row[0]);
        Assert.Equal(kit.A, Convert.ToInt64(row[0], CultureInfo.InvariantCulture));
        Assert.Equal(3m, (decimal)row[1]!);
    }

    /// <summary>
    /// F71: in a year layout something typed in February beside the year's value of January is not on the page; the view by permit has the
    /// year's value once, in January, also when the leftover was divided between two permits. An older layout keeps what was typed.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-year-table-typed-leftover-in-long-view")]
    [InlineData(1, "202601 7")]
    [InlineData(0, "202601 7; 202602 1; 202602 2")]
    public async Task A_value_of_the_year_is_counted_once_beside_a_leftover_of_another_month(int layout, string expected)
    {
        const int february = 202602;
        var kit = await BuildAsync(Guid.NewGuid().ToString("N")[..8].ToUpperInvariant());
        var january = await RowAsync(kit, kit.T, "R6", 6);
        await CellAsync(kit.T, january, kit.Col["PERMIT"], permit: kit.A);
        await CellAsync(kit.T, january, kit.Col["Q"], 7);
        await SegmentAsync(kit, kit.T, "R6", new DateOnly(2026, 2, 15), kit.B);
        await PartsAsync(
            kit, kit.T, "R6", kit.Col["Q"], february,
            (kit.A, new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 14), 1m), (kit.B, new DateOnly(2026, 2, 15), new DateOnly(2026, 2, 28), 2m));

        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        var rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
        await using (var db = sql.CreateContext())
        {
            db.TableInstances.Add(new TableInstance(new PeriodKey(february), instanceId, kit.DocumentId, kit.T, Now));
            db.TableRows.Add(new TableRow(new PeriodKey(february), rowId, instanceId, RowKey.Create("R6"), 6, Now));
            await db.SaveChangesAsync();
        }

        await using (var connection = new SqlConnection(sql.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                "INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated) "
                + $"VALUES ({february}, {rowId}, {kit.Col["Q"]}, {kit.T}, 3, 0); "
                + $"UPDATE v SET Layout = {layout} FROM cfg.TemplateVersion AS v JOIN cfg.SheetDef AS s ON s.TemplateVersionId = v.Id "
                + $"JOIN cfg.TableDef AS t ON t.SheetDefId = s.Id WHERE t.Id = {kit.T};";
            await command.ExecuteNonQueryAsync();
        }

        var shown = (await QueryAsync(
                "SELECT PeriodKey, ValueNumeric FROM rpt.v_DocumentCellsByPermit "
                + $"WHERE DocumentId = {kit.DocumentId} AND ColumnCode = N'Q' ORDER BY PeriodKey, PartNo"))
            .Select(r => string.Create(CultureInfo.InvariantCulture, $"{r[0]} {Convert.ToDecimal(r[1], CultureInfo.InvariantCulture):0.#}"));
        Assert.Equal(expected, string.Join("; ", shown));
    }

    /// <summary>
    /// C-10 (аудит 2026-11, рішення PO 11.11): у квартальному проєкті колонка БЕЗ місяця ділиться за періодом комірки, а не
    /// за «місяцем» із <c>PeriodKey.Sequence</c>: зміна дозволу 15.02 усередині Q1 (202601 = 01.01–31.03) ділить комірку Q1,
    /// частини лежать за ключем <c>PeriodKey</c> комірки (202601); зміна 15.05 (поза кварталом) не ділить, дозвіл — чинний
    /// в останній день кварталу.
    /// </summary>
    /// <remarks>
    /// Червоне до C-10: одиниця — січень (Sequence 1), зміна 15.02 її не ділить — один рядок на цілу комірку (дозвіл B), а не
    /// дві частини (A 4 + B 6).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "C-10")]
    public async Task Квартальна_комірка_без_місяця_ділиться_за_періодом_комірки_а_частини_лежать_за_PeriodKey()
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var kit = await BuildAsync(tag);
        long a = kit.A, b = kit.B;
        await QueryAsync(
            "UPDATE p SET PeriodEnd = '2026-03-31' FROM doc.Period AS p JOIN doc.Document AS d ON d.ProjectId = p.ProjectId "
            + $"WHERE d.Id = {kit.DocumentId} AND p.PeriodKey = {Period}; SELECT 1;");

        // R6: B з 15.02 (усередині Q1) — комірка Q поділена 4 (A: 01.01–14.02) + 6 (B: 15.02–31.03), ключ частин = 202601.
        var r6 = await RowAsync(kit, kit.T, "R6", 6);
        await CellAsync(kit.T, r6, kit.Col["PERMIT"], permit: a);
        await CellAsync(kit.T, r6, kit.Col["Q"], 10m);
        await SegmentAsync(kit, kit.T, "R6", new DateOnly(2026, 2, 15), b);
        await PartsAsync(kit, kit.T, "R6", kit.Col["Q"], Period,
            (a, new DateOnly(2026, 1, 1), new DateOnly(2026, 2, 14), 4m), (b, new DateOnly(2026, 2, 15), new DateOnly(2026, 3, 31), 6m));

        // R7: B з 15.05 (поза Q1) — квартал не ділиться, дозвіл на 31.03 — A.
        var r7 = await RowAsync(kit, kit.T, "R7", 7);
        await CellAsync(kit.T, r7, kit.Col["PERMIT"], permit: a);
        await CellAsync(kit.T, r7, kit.Col["Q"], 5m);
        await SegmentAsync(kit, kit.T, "R7", new DateOnly(2026, 5, 15), b);

        var rows = (await QueryAsync(
                "SELECT RowKey, PermitId, IsPart, PartNo, ValueNumeric FROM rpt.v_DocumentCellsByPermit "
                + $"WHERE DocumentId = {kit.DocumentId} AND ColumnCode = N'Q' ORDER BY RowKey, PartNo"))
            .Select(r => (
                Row: (string)r[0]!, Permit: Convert.ToInt64(r[1], CultureInfo.InvariantCulture), IsPart: (bool)r[2]!,
                PartNo: r[3] is null ? (int?)null : Convert.ToInt32(r[3], CultureInfo.InvariantCulture), Value: (decimal)r[4]!))
            .ToList();

        Assert.Equal(
            [
                ("R6", a, true, (int?)1, 4m),
                ("R6", b, true, 2, 6m),
                ("R7", a, false, null, 5m),
            ],
            rows);
    }

    // ── helpers ─────────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Звітний набір із ключем дозволу «чинний на кінець місяця» (PLAN.md 14.4) бере той самий дозвіл, що й
    /// <c>rpt.v_DocumentCellsByPermit</c>: рядок із історією — дозвіл останнього дня місяця, без історії — як записано.
    /// </summary>
    [Fact]
    public async Task Набір_з_ключем_на_кінець_періоду_бере_дозвіл_останнього_дня()
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var kit = await BuildAsync(tag);

        // Період документа — січень 2026 (кінець 31.01). R1: база A, з 15.01 — B (до кінця періоду → B).
        // R2: без історії — A. R3: база A, з 10.02 — B (після кінця періоду → ще A).
        var r1 = await RowAsync(kit, kit.T, "R1", 1);
        await CellAsync(kit.T, r1, kit.Col["PERMIT"], permit: kit.A);
        await CellAsync(kit.T, r1, kit.Col["Q"], 4m);
        await SegmentAsync(kit, kit.T, "R1", new DateOnly(2026, 1, 15), kit.B);
        var r2 = await RowAsync(kit, kit.T, "R2", 2);
        await CellAsync(kit.T, r2, kit.Col["PERMIT"], permit: kit.A);
        await CellAsync(kit.T, r2, kit.Col["Q"], 2m);
        var r3 = await RowAsync(kit, kit.T, "R3", 3);
        await CellAsync(kit.T, r3, kit.Col["PERMIT"], permit: kit.A);
        await CellAsync(kit.T, r3, kit.Col["Q"], 1m);
        await SegmentAsync(kit, kit.T, "R3", new DateOnly(2026, 2, 10), kit.B);

        var template = $"J5T{tag}";
        string keyColumn;
        await using (var db = sql.CreateContext())
        {
            await new ReportViewGenerator(db).GenerateAsync(null, default);
            var generator = new ReportDatasetViewGenerator(db);
            await generator.GenerateRegistryViewsAsync(null, default);
            var schema = await generator.DescribeSourceAsync(template, "S", "T", ReportDatasetSourceShape.Wide, default);
            Assert.True(schema.Exists, schema.ViewName);
            keyColumn = schema.Columns.Single(c => c.Name.StartsWith("PERMIT", StringComparison.Ordinal) && c.Name.EndsWith("_Id", StringComparison.Ordinal)).Name;
        }

        DatasetSourceSpec Source(string? asOf) => new(
            null, template, "S", "T", ReportDatasetSourceShape.Wide, null, null, null, null, null,
            new Dictionary<string, DatasetMapSpec> { ["PermitCode"] = new(ReportDatasetMapKind.Column, Column: "_EntryCode", Join: "permit") },
            [new("permit", ReportDatasetJoinKind.PermitHeader, new DatasetJoinTarget(PermitType: $"J5{tag}"), [new(keyColumn, "_EntryId", null, asOf)])]);

        async Task<List<string>> RowsAsync(string code, string? asOf)
        {
            var spec = new ReportDatasetSpec(
                ReportDatasetSpec.CurrentSchema, code, new Dictionary<string, string> { ["en"] = code }, null, null,
                [new("PermitCode", ReportDatasetColumnKind.Text)], [Source(asOf)]);
            await using var db = sql.CreateContext();
            var store = new ReportDatasetStore(db);
            var id = (await store.CreateAsync(spec, Now, default))!.Value;
            var draft = await store.GetDraftAsync(id, default);
            Assert.NotNull(await store.PublishDraftAsync(id, draft!.RowVersion, kit.UserId, "test", Now, default));
            var result = Assert.Single(await new ReportDatasetViewGenerator(db).GenerateAsync(id, default));
            Assert.True(result.Action == "Created", $"{result.Action}: {result.Warning}");
            return (await QueryAsync(
                    $"SELECT _RowKey, PermitCode FROM rpt.[ds_{code}] WHERE _DocumentId = {kit.DocumentId} ORDER BY _RowKey"))
                .Select(r => $"{r[0]}|{r[1]}").ToList();
        }

        var asWritten = await RowsAsync($"Wr{tag}", null);
        var atPeriodEnd = await RowsAsync($"Pe{tag}", DatasetJoinKey.AsOfPeriodEnd);

        // Як записано: у комірці дозволу всіх рядків стоїть A.
        Assert.Equal([$"R1|A{tag}", $"R2|A{tag}", $"R3|A{tag}"], asWritten);
        // На кінець періоду: R1 уже B (зміна з 15.01), R2 без історії та R3 зі зміною після періоду — A.
        Assert.Equal([$"R1|B{tag}", $"R2|A{tag}", $"R3|A{tag}"], atPeriodEnd);
    }

    /// <summary>
    /// Джерело набору «факт за дозволом» (PLAN.md 14.4): рядок на комірку й дозвіл, поділений місяць — рядок на частину;
    /// сума набору дорівнює сумі комірок, а приєднання дозволу за <c>Permit_Id</c> дає його поля.
    /// </summary>
    [Fact]
    public async Task Набір_з_джерелом_факт_за_дозволом_ділить_місяць_між_дозволами_без_подвоєння()
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var kit = await BuildAsync(tag);
        long a = kit.A, b = kit.B;

        // R1: база A, з 15.03 — B; березень 12 поділено 5.5 (A) + 6.5 (B); лютий 4 (A); квітень 7 (B). R2 без історії: березень 2 (A).
        var r1 = await RowAsync(kit, kit.T, "R1", 1);
        await CellAsync(kit.T, r1, kit.Col["PERMIT"], permit: a);
        await CellAsync(kit.T, r1, kit.Col["M02"], 4m);
        await CellAsync(kit.T, r1, kit.Col["M03"], 12m);
        await CellAsync(kit.T, r1, kit.Col["M04"], 7m);
        await SegmentAsync(kit, kit.T, "R1", new DateOnly(2026, 3, 15), b);
        await PartsAsync(kit, kit.T, "R1", kit.Col["M03"], 202603,
            (a, new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 14), 5.5m), (b, new DateOnly(2026, 3, 15), new DateOnly(2026, 3, 31), 6.5m));
        var r2 = await RowAsync(kit, kit.T, "R2", 2);
        await CellAsync(kit.T, r2, kit.Col["PERMIT"], permit: a);
        await CellAsync(kit.T, r2, kit.Col["M03"], 2m);

        var template = $"J5T{tag}";
        var code = $"Pf{tag}";
        await using (var db = sql.CreateContext())
        {
            await new ReportViewGenerator(db).GenerateAsync(null, default);
            var generator = new ReportDatasetViewGenerator(db);
            await generator.GenerateRegistryViewsAsync(null, default);
            var schema = await generator.DescribeSourceAsync(template, "S", "T", ReportDatasetSourceShape.PermitFact, default);
            Assert.True(schema.Exists, schema.ViewName);
            Assert.EndsWith("_p", schema.ViewName, StringComparison.Ordinal);
            Assert.Contains(schema.Columns, c => c.Name == "Value" && !c.IsService);
            Assert.Contains(schema.Columns, c => c.Name == "_Month" && c.IsService);

            var source = new DatasetSourceSpec(
                null, template, "S", "T", ReportDatasetSourceShape.PermitFact, null, null, null, null, null,
                new Dictionary<string, DatasetMapSpec>
                {
                    ["Value"] = new(ReportDatasetMapKind.Column, Column: "Value"),
                    ["Col"] = new(ReportDatasetMapKind.Column, Column: "ColumnCode"),
                    ["Mon"] = new(ReportDatasetMapKind.Service, Service: "month"),
                    ["PermitCode"] = new(ReportDatasetMapKind.Column, Column: "_EntryCode", Join: "permit"),
                },
                [new("permit", ReportDatasetJoinKind.PermitHeader, new DatasetJoinTarget(PermitType: $"J5{tag}"), [new("Permit_Id", "_EntryId")])]);
            var spec = new ReportDatasetSpec(
                ReportDatasetSpec.CurrentSchema, code, new Dictionary<string, string> { ["en"] = code }, null, null,
                [new("Value", ReportDatasetColumnKind.Number), new("Col", ReportDatasetColumnKind.Text), new("Mon", ReportDatasetColumnKind.Key),
                 new("PermitCode", ReportDatasetColumnKind.Text)],
                [source]);
            var store = new ReportDatasetStore(db);
            var id = (await store.CreateAsync(spec, Now, default))!.Value;
            var draft = await store.GetDraftAsync(id, default);
            Assert.NotNull(await store.PublishDraftAsync(id, draft!.RowVersion, kit.UserId, "test", Now, default));
            var result = Assert.Single(await generator.GenerateAsync(id, default));
            Assert.True(result.Action == "Created", $"{result.Action}: {result.Warning}");
        }

        var rows = (await QueryAsync(
                $"SELECT _RowKey, Mon, PermitCode, Value, _PermitSource FROM rpt.[ds_{code}] WHERE _DocumentId = {kit.DocumentId} ORDER BY _RowKey, Mon, PermitCode"))
            .Select(r => FormattableString.Invariant($"{r[0]}|{r[1]}|{r[2]}|{Convert.ToDecimal(r[3], CultureInfo.InvariantCulture):0.##}|{r[4]}")).ToList();

        Assert.Equal(
            [$"R1|2|A{tag}|4|row", $"R1|3|A{tag}|5.5|row", $"R1|3|B{tag}|6.5|row", $"R1|4|B{tag}|7|row", $"R2|3|A{tag}|2|row"],
            rows);
    }

    /// <summary>
    /// Two templates with permits of their own: a report names the permit of a number by the code of its entry and by the number written in the field
    /// with the role <c>permit.number</c>, whatever that field is called; without one by its code, as <c>rpt.v_Permit</c> does. Both are those of
    /// today, also in a month that was approved before the permit was renumbered. <c>PermitCode</c> stays what it was: the name.
    /// </summary>
    [Fact]
    [Trait("Requirement", "F161")]
    public async Task A_report_shows_the_code_and_the_number_the_permit_has_today()
    {
        foreach (var (field, number, renumbered) in new[] { ("INVENTED_NO", "XQ-17/4", "XQ-18/1"), ("OTHER_NAME", "77", "78") })
        {
            var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
            var kit = await BuildAsync(tag);
            foreach (var (key, ordinal, permit) in new[] { ("R1", 1, kit.A), ("R2", 2, kit.B) })
            {
                var row = await RowAsync(kit, kit.T, key, ordinal);
                await CellAsync(kit.T, row, kit.Col["PERMIT"], permit: permit);
                await CellAsync(kit.T, row, kit.Col["M03"], 2m);
            }

            await using var db = sql.CreateContext();
            var registryId = await db.RegistryEntries.Where(e => e.Id == kit.A).Select(e => e.RegistryDefId).SingleAsync();
            foreach (var (code, ordinal, role, value) in new[] { (field, 1, "permit.number", number), ("INVENTED_NOTE", 2, (string?)null, "a note") })
            {
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO cfg.RegistryFieldDef (RegistryDefId, Code, NameL10n, DataType, Ordinal, IsRequired, IsKey, SystemRole)
                    VALUES ({registryId}, {code}, {"{\"en\":\"Invented\"}"}, {(byte)CellDataType.String}, {ordinal}, 0, 0, {role});
                    INSERT INTO dic.RegistryValue (RegistryEntryId, RegistryFieldDefId, ValueString) VALUES ({kit.A}, SCOPE_IDENTITY(), {value});
                    """);
            }

            Assert.Equal([$"R1 A A{tag} {number}", $"R2 B B{tag} B{tag}"], await ShownAsync());

            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status)
                SELECT {kit.DocumentId}, SheetDefId, {Period}, 2 FROM cfg.TableDef WHERE Id = {kit.T};
                UPDATE v SET ValueString = {renumbered}
                  FROM dic.RegistryValue AS v JOIN cfg.RegistryFieldDef AS f ON f.Id = v.RegistryFieldDefId
                 WHERE v.RegistryEntryId = {kit.A} AND f.Code = {field};
                """);

            Assert.Equal([$"R1 A A{tag} {renumbered}", $"R2 B B{tag} B{tag}"], await ShownAsync(status: 2));

            async Task<IEnumerable<string>> ShownAsync(int status = 0)
                => (await QueryAsync($"""
                    SELECT RowKey, PermitCode, PermitEntryCode, PermitNumber FROM rpt.v_DocumentCellsByPermit
                     WHERE DocumentId = {kit.DocumentId} AND Status = {status} ORDER BY RowKey
                    """)).Select(r => string.Join(' ', r));
        }
    }

    /// <summary>
    /// Ключ «чинний на кінець місяця» у джерелі «місяць — рядок»: дата береться з МІСЯЦЯ РЯДКА (<c>_Month</c>), а не з
    /// періоду документа. Рядок із дозволом A і зміною на B з 15.03: лютий — A (базовий дозвіл рядка), березень — B.
    /// </summary>
    [Fact]
    public async Task Набір_місяць_рядок_з_ключем_на_кінець_місяця_бере_дозвіл_свого_місяця()
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var kit = await BuildAsync(tag);

        var r1 = await RowAsync(kit, kit.T, "R1", 1);
        await CellAsync(kit.T, r1, kit.Col["PERMIT"], permit: kit.A);
        await CellAsync(kit.T, r1, kit.Col["V_M02"], 4m);
        await CellAsync(kit.T, r1, kit.Col["V_M03"], 12m);
        await SegmentAsync(kit, kit.T, "R1", new DateOnly(2026, 3, 15), kit.B);

        var template = $"J5T{tag}";
        string keyColumn;
        await using (var db = sql.CreateContext())
        {
            await new ReportViewGenerator(db).GenerateAsync(null, default);
            var generator = new ReportDatasetViewGenerator(db);
            await generator.GenerateRegistryViewsAsync(null, default);
            var schema = await generator.DescribeSourceAsync(template, "S", "T", ReportDatasetSourceShape.MonthRows, default);
            Assert.True(schema.Exists, schema.ViewName);
            Assert.Contains(schema.Columns, c => c.Name == "V");
            keyColumn = schema.Columns.Single(c => c.Name.StartsWith("PERMIT", StringComparison.Ordinal) && c.Name.EndsWith("_Id", StringComparison.Ordinal)).Name;
        }

        async Task<List<string>> RowsAsync(string code, string? asOf)
        {
            var source = new DatasetSourceSpec(
                null, template, "S", "T", ReportDatasetSourceShape.MonthRows, null, null, null, null, null,
                new Dictionary<string, DatasetMapSpec>
                {
                    ["V"] = new(ReportDatasetMapKind.Column, Column: "V"),
                    ["Mon"] = new(ReportDatasetMapKind.Service, Service: "month"),
                    ["PermitCode"] = new(ReportDatasetMapKind.Column, Column: "_EntryCode", Join: "permit"),
                },
                [new("permit", ReportDatasetJoinKind.PermitHeader, new DatasetJoinTarget(PermitType: $"J5{tag}"), [new(keyColumn, "_EntryId", null, asOf)])]);
            var spec = new ReportDatasetSpec(
                ReportDatasetSpec.CurrentSchema, code, new Dictionary<string, string> { ["en"] = code }, null, null,
                [new("V", ReportDatasetColumnKind.Number), new("Mon", ReportDatasetColumnKind.Key), new("PermitCode", ReportDatasetColumnKind.Text)],
                [source]);
            await using var db = sql.CreateContext();
            var store = new ReportDatasetStore(db);
            var id = (await store.CreateAsync(spec, Now, default))!.Value;
            var draft = await store.GetDraftAsync(id, default);
            Assert.NotNull(await store.PublishDraftAsync(id, draft!.RowVersion, kit.UserId, "test", Now, default));
            var result = Assert.Single(await new ReportDatasetViewGenerator(db).GenerateAsync(id, default));
            Assert.True(result.Action == "Created", $"{result.Action}: {result.Warning}");
            return (await QueryAsync(
                    $"SELECT Mon, PermitCode, V FROM rpt.[ds_{code}] WHERE _DocumentId = {kit.DocumentId} AND V IS NOT NULL ORDER BY Mon"))
                .Select(r => FormattableString.Invariant($"{r[0]}|{r[1]}|{Convert.ToDecimal(r[2], CultureInfo.InvariantCulture):0.##}")).ToList();
        }

        // «Як записано»: колонка дозволу немісячна, у місячних рядках вʼюхи її немає — дозвіл порожній.
        Assert.Equal(["2||4", "3||12"], await RowsAsync($"Mw{tag}", null));
        // «На кінець місяця»: лютий — базовий дозвіл рядка (A), березень — B (зміна з 15.03).
        Assert.Equal([$"2|A{tag}|4", $"3|B{tag}|12"], await RowsAsync($"Me{tag}", DatasetJoinKey.AsOfPeriodEnd));
    }

    /// <summary>The document's tables, rows, cells and parts also in the archive, under the same keys: the state in the middle of a transfer.</summary>
    private Task<List<object?[]>> CopyToArchiveAsync(Kit kit)
        => QueryAsync($"""
            INSERT INTO arc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
            SELECT i.PeriodKey, i.Id, i.DocumentId, i.TableDefId, i.CreatedAt, i.ModifiedAt, i.SheetCopyId
              FROM doc.TableInstance AS i WHERE i.DocumentId = {kit.DocumentId};
            INSERT INTO arc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, ModifiedAt, IsOrphaned)
            SELECT r.PeriodKey, r.Id, r.TableInstanceId, r.RowKey, r.RowDefId, r.Ordinal, r.IsDeleted, r.ModifiedAt, r.IsOrphaned
              FROM doc.TableRow AS r WHERE r.TableInstanceId IN (SELECT i.Id FROM doc.TableInstance AS i WHERE i.DocumentId = {kit.DocumentId});
            INSERT INTO arc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString, ValueNumeric, ValueDate,
                                       ValueBool, ValueRegistryEntryId, ValueUnitId, IsCalculated, IsEmpty)
            SELECT c.PeriodKey, c.TableRowId, c.ColumnDefId, c.TableDefId, c.ValueString, c.ValueNumeric, c.ValueDate,
                   c.ValueBool, c.ValueRegistryEntryId, c.ValueUnitId, c.IsCalculated, c.IsEmpty
              FROM doc.CellValue AS c
             WHERE c.TableRowId IN (SELECT r.Id FROM doc.TableRow AS r WHERE r.TableInstanceId IN (SELECT i.Id FROM doc.TableInstance AS i WHERE i.DocumentId = {kit.DocumentId}));
            INSERT INTO arc.CellPermitPart (PeriodKey, Id, DocumentId, TableDefId, SheetCopyId, RowKey, ColumnDefId, PartNo,
                                            RegistryEntryId, DayFrom, DayTo, ValueNumeric, MethodologyId, OutputCode, SubstanceEntryId)
            SELECT q.PeriodKey, q.Id, q.DocumentId, q.TableDefId, q.SheetCopyId, q.RowKey, q.ColumnDefId, q.PartNo,
                   q.RegistryEntryId, q.DayFrom, q.DayTo, q.ValueNumeric, q.MethodologyId, q.OutputCode, q.SubstanceEntryId
              FROM doc.CellPermitPart AS q WHERE q.DocumentId = {kit.DocumentId};
            SELECT 1;
            """);

    /// <summary>The live copy goes, as after the partition is emptied.</summary>
    private Task<List<object?[]>> RemoveLiveAsync(Kit kit)
        => QueryAsync($"""
            DELETE FROM doc.CellPermitPart WHERE DocumentId = {kit.DocumentId};
            DELETE c FROM doc.CellValue AS c
             WHERE c.TableRowId IN (SELECT r.Id FROM doc.TableRow AS r WHERE r.TableInstanceId IN (SELECT i.Id FROM doc.TableInstance AS i WHERE i.DocumentId = {kit.DocumentId}));
            DELETE FROM doc.TableRow WHERE TableInstanceId IN (SELECT i.Id FROM doc.TableInstance AS i WHERE i.DocumentId = {kit.DocumentId});
            DELETE FROM doc.TableInstance WHERE DocumentId = {kit.DocumentId};
            SELECT 1;
            """);

    /// <summary>Nothing of the document stays in the archive for the tests that count a whole partition.</summary>
    private Task<List<object?[]>> RemoveArchivedAsync(Kit kit)
        => QueryAsync($"""
            DELETE FROM arc.CellPermitPart WHERE DocumentId = {kit.DocumentId};
            DELETE c FROM arc.CellValue AS c
             WHERE c.TableRowId IN (SELECT r.Id FROM arc.TableRow AS r WHERE r.TableInstanceId IN (SELECT i.Id FROM arc.TableInstance AS i WHERE i.DocumentId = {kit.DocumentId}));
            DELETE FROM arc.TableRow WHERE TableInstanceId IN (SELECT i.Id FROM arc.TableInstance AS i WHERE i.DocumentId = {kit.DocumentId});
            DELETE FROM arc.TableInstance WHERE DocumentId = {kit.DocumentId};
            SELECT 1;
            """);

    private sealed record Kit(
        long DocumentId, int T, int H, Dictionary<string, int> Col, int HeaderField, long A, long B, int UserId);

    /// <summary>F248: a permit whose name is no JSON shows its code; its numbers and those of the other permits stay in both views.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F248")]
    public async Task A_permit_whose_name_is_no_json_shows_its_code_and_keeps_the_numbers()
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var kit = await BuildAsync(tag);
        var r1 = await RowAsync(kit, kit.T, "R1", 1);
        await CellAsync(kit.T, r1, kit.Col["PERMIT"], permit: kit.A);
        await CellAsync(kit.T, r1, kit.Col["M02"], 4m);
        var r2 = await RowAsync(kit, kit.T, "R2", 2);
        await CellAsync(kit.T, r2, kit.Col["PERMIT"], permit: kit.B);
        await CellAsync(kit.T, r2, kit.Col["M02"], 7m);
        try
        {
            await QueryAsync($"UPDATE dic.RegistryEntry SET DisplayL10n = N'no json' WHERE Id = {kit.A}");
            foreach (var view in new[] { "v_DocumentNumbersByPermit", "v_DocumentCellsByPermit" })
            {
                var rows = await QueryAsync($"SELECT RowKey, PermitCode, ValueNumeric FROM rpt.{view} WHERE DocumentId = {kit.DocumentId} ORDER BY RowKey");
                Assert.Equal([("R1", $"A{tag}", 4m), ("R2", "B", 7m)], rows.Select(r => ((string)r[0]!, (string)r[1]!, (decimal)r[2]!)).ToList());
            }
        }
        finally
        {
            await QueryAsync($$"""UPDATE dic.RegistryEntry SET DisplayL10n = N'{"en":"A"}' WHERE Id = {{kit.A}}""");
        }
    }

    private async Task<Kit> BuildAsync(string tag)
    {
        await using var db = sql.CreateContext();

        // Permit type (published) and two permits.
        var header = new RegistryDef(EcrCode.Create($"PRM_J5{tag}"), Name("J5 permits"), isTemporal: true);
        db.RegistryDefs.Add(header);
        await db.SaveChangesAsync();
        var type = new PermitTypeDef(EcrCode.Create($"J5{tag}"), Name("J5"), PermitCategory.Air, header.Id);
        db.PermitTypeDefs.Add(type);
        await db.SaveChangesAsync();
        type.Publish(1, Now);
        var a = new RegistryEntry(header.Id, EcrCode.Create($"A{tag}"), Name("A"), 1, Now);
        var b = new RegistryEntry(header.Id, EcrCode.Create($"B{tag}"), Name("B"), 1, Now);
        db.RegistryEntries.AddRange(a, b);
        var user = new User($"j5_{tag}", "J5", AuthProvider.Local);
        user.SetPassword("not-a-real-hash");
        db.Users.Add(user);
        await db.SaveChangesAsync();

        // Template: header permit field; T — permit column + month columns (Feb–May); H — month columns only.
        var template = new Template(EcrCode.Create($"J5T{tag}"), Name("J5"), 1, Now);
        db.Templates.Add(template);
        await db.SaveChangesAsync();
        var version = new TemplateVersion(template.Id, "1", 1, Now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();
        var field = new HeaderFieldDef(version.Id, EcrCode.Create("PERMIT_H"), Name("Permit"), 1, CellDataType.Lookup);
        field.SetLookup(header.Id);
        db.HeaderFieldDefs.Add(field);
        var sheet = new SheetDef(version.Id, EcrCode.Create("S"), Name("S"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var t = new TableDef(sheet.Id, EcrCode.Create("T"), Name("T"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        var h = new TableDef(sheet.Id, EcrCode.Create("H"), Name("H"), 2, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.AddRange(t, h);
        await db.SaveChangesAsync();

        var cols = new Dictionary<string, ColumnDef>(StringComparer.Ordinal);
        var permit = new ColumnDef(t.Id, EcrCode.Create("PERMIT"), Name("PERMIT"), 1, CellDataType.Lookup);
        permit.SetLookup(header.Id);
        cols["PERMIT"] = permit;
        for (byte m = 2; m <= 5; m++)
        {
            cols[$"M0{m}"] = Month(t.Id, m, m);
        }

        // Місячна родина V_M02, V_M03 — для вʼюхи «місяць — рядок» (вона збирає <Код>_Mnn в одну колонку <Код>).
        foreach (byte m in new byte[] { 2, 3 })
        {
            var family = new ColumnDef(t.Id, EcrCode.Create($"V_M0{m}"), Name($"V_M0{m}"), 30 + m, CellDataType.Decimal);
            family.SetMonth(true, m);
            cols[$"V_M0{m}"] = family;
        }

        cols["Q"] = new ColumnDef(t.Id, EcrCode.Create("Q"), Name("Q"), 20, CellDataType.Decimal);   // C-10: колонка БЕЗ місяця
        // F171: numbers of template formulas, one of no month and one of March.
        cols["CALC"] = new ColumnDef(t.Id, EcrCode.Create("CALC"), Name("CALC"), 40, CellDataType.Formula);
        cols["CF_M03"] = new ColumnDef(t.Id, EcrCode.Create("CF_M03"), Name("CF_M03"), 41, CellDataType.Formula);
        cols["CF_M03"].SetMonth(true, 3);
        // F200: filled in by a methodology, one of no month and one of March.
        cols["RES"] = new ColumnDef(t.Id, EcrCode.Create("RES"), Name("RES"), 42, CellDataType.Calculated);
        cols["RS_M03"] = new ColumnDef(t.Id, EcrCode.Create("RS_M03"), Name("RS_M03"), 43, CellDataType.Calculated);
        cols["RS_M03"].SetMonth(true, 3);
        cols["H.M02"] = Month(h.Id, 2, 1);
        cols["H.M03"] = Month(h.Id, 3, 2);
        db.ColumnDefs.AddRange(cols.Values);
        await db.SaveChangesAsync();
        version.Publish(1, Now);
        await db.SaveChangesAsync();

        // Project (monthly) with period 202601 and the document.
        var policyId = await db.PeriodPolicies.Select(p => p.Id).FirstAsync();
        var project = new Ecr.Domain.Entities.Documents.Project(
            EcrCode.Create("PRJ" + tag), Name(tag), new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31),
            version.Id, PeriodKind.Monthly, policyId, "Asia/Atyrau");
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        db.Periods.Add(new Period(project.Id, new PeriodKey(Period), 1, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));
        var document = new Document(project.Id, "DOC" + tag, 1, Now);
        db.Documents.Add(document);
        await db.SaveChangesAsync();

        return new Kit(document.Id, t.Id, h.Id, cols.ToDictionary(c => c.Key, c => c.Value.Id, StringComparer.Ordinal),
            field.Id, a.Id, b.Id, user.Id);

        static ColumnDef Month(int tableId, byte month, int ordinal)
        {
            var column = new ColumnDef(tableId, EcrCode.Create($"M0{month}"), Name($"M0{month}"), ordinal + 1, CellDataType.Decimal);
            column.SetMonth(true, month);
            return column;
        }
    }

    private readonly Dictionary<int, long> instances = [];

    /// <summary>A row of the table's instance in the period (the instance is created on first use).</summary>
    private async Task<long> RowAsync(Kit kit, int tableId, string rowKey, int ordinal)
    {
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var key = new PeriodKey(Period);
        await using var db = sql.CreateContext();
        if (!instances.TryGetValue(tableId, out var instanceId))
        {
            instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
            db.TableInstances.Add(new TableInstance(key, instanceId, kit.DocumentId, tableId, Now));
            instances[tableId] = instanceId;
        }

        var rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
        db.TableRows.Add(new TableRow(key, rowId, instanceId, RowKey.Create(rowKey), ordinal, Now));
        await db.SaveChangesAsync();
        return rowId;
    }

    private async Task CellAsync(int tableId, long rowId, int columnId, decimal? value = null, long? permit = null, bool calculated = false, int period = Period)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueRegistryEntryId, IsCalculated) "
            + "VALUES (@p, @r, @c, @t, @v, @e, @calc)";
        command.Parameters.AddWithValue("@p", period);
        command.Parameters.AddWithValue("@r", rowId);
        command.Parameters.AddWithValue("@c", columnId);
        command.Parameters.AddWithValue("@t", tableId);
        command.Parameters.AddWithValue("@v", (object?)value ?? DBNull.Value);
        command.Parameters.AddWithValue("@e", (object?)permit ?? DBNull.Value);
        command.Parameters.AddWithValue("@calc", calculated);
        await command.ExecuteNonQueryAsync();
    }

    private async Task SegmentAsync(Kit kit, int tableId, string rowKey, DateOnly from, long permit)
    {
        await using var db = sql.CreateContext();
        db.PermitSegments.Add(PermitSegment.ForRow(kit.DocumentId, tableId, null, rowKey, kit.Col["PERMIT"], from, permit, kit.UserId, Now));
        await db.SaveChangesAsync();
    }

    private async Task PartsAsync(
        Kit kit, int tableId, string rowKey, int columnId, int monthKey, params (long Permit, DateOnly From, DateOnly To, decimal? Value)[] parts)
    {
        await using var db = sql.CreateContext();
        for (var i = 0; i < parts.Length; i++)
        {
            db.CellPermitParts.Add(new CellPermitPart(
                monthKey, kit.DocumentId, tableId, null, rowKey, columnId, (byte)(i + 1), parts[i].Permit, parts[i].From, parts[i].To, parts[i].Value));
        }

        await db.SaveChangesAsync();
    }

    private async Task<List<object?[]>> QueryAsync(string text)
    {
        var list = new List<object?[]>();
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;   // the plan of the long views is made on a busy machine for more than thirty seconds
        command.CommandText = text;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var values = new object?[reader.FieldCount];
            reader.GetValues(values!);
            list.Add([.. values.Select(v => v is DBNull ? null : v)]);
        }

        return list;
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
