// tests/Ecr.Infrastructure.Tests/Reporting/DocumentCellsByPermitViewTests.DatasetPermit.cs
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// F309: a data set whose key is "the permit in force at the end of the period" gives a row the same permit as <c>rpt.v_DocumentNumbersByPermit</c>:
/// after a move that renamed the permit column or its table, and in a year sheet that has its months in rows.
/// </summary>
public sealed partial class DocumentCellsByPermitViewTests
{
    /// <summary>
    /// The row stands on version 1 (column PERMIT), the project on version 2, where the column is PERMIT2: the move took the change of 15.01 along.
    /// The data set may name the column, and the table, as either version does.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F309")]
    [InlineData("T", "T", "PERMIT", ReportDatasetSourceShape.Wide)]
    [InlineData("T", "T", "PERMIT2", ReportDatasetSourceShape.Wide)]
    [InlineData("T", "T", "PERMIT", ReportDatasetSourceShape.MonthRows)]
    [InlineData("T2", "T", "PERMIT", ReportDatasetSourceShape.Wide)]
    [InlineData("T2", "T2", "PERMIT2", ReportDatasetSourceShape.Wide)]
    [InlineData("T2", "T", "PERMIT2", ReportDatasetSourceShape.Wide)]
    [InlineData("T2", "T2", "PERMIT", ReportDatasetSourceShape.Wide)]
    [InlineData("T2", "T2", "PERMIT2", ReportDatasetSourceShape.MonthRows)]
    public async Task A_data_set_finds_the_permit_changes_a_move_took_to_another_name(string tableNow, string table, string column, ReportDatasetSourceShape shape)
    {
        var kit = await CalculatedAsync();
        await MoveAsync(kit, tableNow);
        string[] expected = [$"R1|{kit.B}", $"R2|{kit.A}", $"R3|{kit.A}"];

        Assert.Equal(expected, await LinesAsync($"SELECT RowKey, PermitId FROM rpt.v_DocumentNumbersByPermit WHERE DocumentId = {kit.DocumentId} AND ColumnCode = N'CALC' ORDER BY RowKey"));
        var where = shape == ReportDatasetSourceShape.MonthRows ? " AND _Month = 0" : string.Empty;
        Assert.Equal(expected, await DatasetPermitsAsync(kit, table, $"{column}_Id", null, shape, where));
    }

    /// <summary>
    /// F326: "a fact per permit" of a table that a move gave another code. The table view of either code has the row, so either gives its numbers, each
    /// as often as the view of the numbers itself does.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F326")]
    [InlineData("T")]
    [InlineData("T2")]
    public async Task A_permit_fact_has_the_numbers_of_the_table_under_both_of_its_codes(string table)
    {
        var kit = await CalculatedAsync();
        await MoveAsync(kit, "T2");
        var beside = await ProjectOnTheVersionAfterAsync(kit);
        var template = (string)Assert.Single(await QueryAsync($"""
            SELECT t.Code FROM cfg.TableDef AS d JOIN cfg.SheetDef AS s ON s.Id = d.SheetDefId JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
              JOIN cfg.Template AS t ON t.Id = v.TemplateId WHERE d.Id = {kit.T}
            """))[0]!;
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(300);
        foreach (var version in await QueryAsync($"SELECT v.Id FROM cfg.TemplateVersion AS v JOIN cfg.Template AS t ON t.Id = v.TemplateId WHERE t.Code = N'{template}' ORDER BY v.Id"))
        {
            await new ReportViewGenerator(db).GenerateAsync((int)version[0]!, default);
        }

        var schema = await new ReportDatasetViewGenerator(db).DescribeSourceAsync(template, "S", table, ReportDatasetSourceShape.PermitFact, default);
        var expected = await LinesAsync($"SELECT RowKey, ColumnCode, PermitId, SUM(ValueNumeric) FROM rpt.v_DocumentCellsByPermit WHERE DocumentId = {kit.DocumentId} AND TableCode = N'T' GROUP BY RowKey, ColumnCode, PermitId ORDER BY RowKey, ColumnCode, PermitId");

        Assert.NotEmpty(expected);
        Assert.Equal(expected, await LinesAsync($"SELECT _RowKey, ColumnCode, Permit_Id, SUM([Value]) FROM rpt.[{schema.ViewName}] WHERE _DocumentId = {kit.DocumentId} GROUP BY _RowKey, ColumnCode, Permit_Id ORDER BY _RowKey, ColumnCode, Permit_Id"));
        // The rename is the first project's own: the numbers of the second are under the code of its table only.
        Assert.Equal(
            table == "T" ? [] : [$"N1|M02|{kit.A}|9"],
            await LinesAsync($"SELECT _RowKey, ColumnCode, Permit_Id, SUM([Value]) FROM rpt.[{schema.ViewName}] WHERE _DocumentId = {beside} GROUP BY _RowKey, ColumnCode, Permit_Id"));
    }

    /// <summary>A project that began on version 2 of <see cref="MoveAsync"/>: one row in T2, 9 of permit A.</summary>
    private async Task<long> ProjectOnTheVersionAfterAsync(Kit kit)
    {
        var after = Assert.Single(await QueryAsync($"""
            SELECT v.Id, t.Id, p.Id, m.Id
              FROM doc.Document AS d JOIN doc.Project AS pr ON pr.Id = d.ProjectId JOIN cfg.TemplateVersion AS v ON v.Id = pr.TemplateVersionId
              JOIN cfg.SheetDef AS s ON s.TemplateVersionId = v.Id JOIN cfg.TableDef AS t ON t.SheetDefId = s.Id AND t.Code = N'T2'
              JOIN cfg.ColumnDef AS p ON p.TableDefId = t.Id AND p.Code = N'PERMIT2' JOIN cfg.ColumnDef AS m ON m.TableDefId = t.Id AND m.Code = N'M02'
             WHERE d.Id = {kit.DocumentId}
            """));
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = sql.CreateContext();
        var project = new Ecr.Domain.Entities.Documents.Project(
            EcrCode.Create("PRJ" + tag), Name(tag), new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), (int)after[0]!, PeriodKind.Monthly,
            await db.PeriodPolicies.Select(p => p.Id).FirstAsync(), "Asia/Atyrau");
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        db.Periods.Add(new Period(project.Id, new PeriodKey(Period), 1, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));
        var document = new Document(project.Id, "DOC" + tag, 1, Now);
        db.Documents.Add(document);
        await db.SaveChangesAsync();
        var table = (int)after[1]!;
        var row = await RowAsync(kit with { DocumentId = document.Id }, table, "N1", 1);
        await CellAsync(table, row, (int)after[2]!, permit: kit.A);
        await CellAsync(table, row, (int)after[3]!, 9m);
        return document.Id;
    }

    /// <summary>
    /// A year sheet with its months in rows: R1 is of March, R2 has no month (January), R3 is of February. The change of R3 from 10.02 counts in it,
    /// and so does a change of the header permit on that day.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F309")]
    [InlineData(ReportDatasetSourceShape.Wide)]
    [InlineData(ReportDatasetSourceShape.MonthRows)]
    public async Task A_data_set_asks_for_the_permit_of_the_month_of_the_row(ReportDatasetSourceShape shape)
    {
        var kit = await CalculatedAsync();
        await YearRowsAsync(kit);
        await QueryAsync($"""
            INSERT INTO doc.DocumentHeaderValue (DocumentId, HeaderFieldDefId, ValueRegistryEntryId, IsEmpty)
            VALUES ({kit.DocumentId}, {kit.HeaderField}, {kit.A}, 0);
            INSERT INTO doc.PermitSegment (DocumentId, HeaderFieldDefId, ValidFrom, RegistryEntryId, CreatedAt, CreatedByUserId)
            VALUES ({kit.DocumentId}, {kit.HeaderField}, '2026-02-10', {kit.B}, '2026-01-02', {kit.UserId});
            """);
        string[] expected = [$"R1|{kit.B}", $"R2|{kit.A}", $"R3|{kit.B}"];
        var where = shape == ReportDatasetSourceShape.MonthRows ? " AND _Month = 0" : string.Empty;

        Assert.Equal(expected, await LinesAsync($"SELECT RowKey, PermitId FROM rpt.v_DocumentNumbersByPermit WHERE DocumentId = {kit.DocumentId} AND ColumnCode = N'CALC' ORDER BY RowKey"));
        Assert.Equal(expected, await DatasetPermitsAsync(kit, "T", "PERMIT_Id", null, shape, where));
        Assert.Equal(expected, await DatasetPermitsAsync(kit, "T", "PERMIT_H_Id", "header", shape, where));
    }

    /// <summary>
    /// Two outputs of one row give the same number, 100, and only one of them is divided. The report of results asks the parts for the result they name,
    /// live and in the archive, as the page does (<c>PermitHistoryReader.AreOf</c>). The views of cells ask for the sum alone: numbers of methodologies are
    /// not in them, and those they have, of template formulas (F200), name no result.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F309")]
    public async Task Parts_of_one_result_never_divide_another_with_the_same_number()
    {
        var kit = await CalculatedAsync();
        var methodologyId = await StoredResultsAsync(kit);
        await PartsAsync(kit, kit.T, "R1", kit.Col["RES"], Period,
            (kit.A, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 14), 40m), (kit.B, new DateOnly(2026, 1, 15), new DateOnly(2026, 1, 31), 60m));
        await NameResultAsync(kit, methodologyId);
        await DivideAsync(kit, "R1", 4m, 6m);
        await QueryAsync($"""
            INSERT INTO calc.CalculationResult (Id, PeriodKey, CalculationRunId, MethodologyVersionId, DocumentId, TableInstanceId, SourceRowKey, OutputCode, Value, UnitId)
            SELECT NEXT VALUE FOR calc.CalculationResultSeq, PeriodKey, CalculationRunId, MethodologyVersionId, DocumentId, TableInstanceId, SourceRowKey, N'SAME', Value, UnitId
              FROM calc.CalculationResult WHERE DocumentId = {kit.DocumentId} AND SourceRowKey = N'R1';
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
            SELECT PeriodKey, Id, {kit.Col["RES"]}, {kit.T}, 100, 1 FROM doc.TableRow WHERE PeriodKey = {Period} AND TableInstanceId = {instances[kit.T]} AND RowKey = N'R1';
            """);

        await CheckAsync();
        try
        {
            await CopyToArchiveAsync(kit);
            await RemoveLiveAsync(kit);
            await CheckAsync();
        }
        finally
        {
            await RemoveArchivedAsync(kit);
        }

        async Task CheckAsync()
        {
            Assert.Equal(["OUT|40|Valid", "OUT|60|Valid", "SAME|100|None"], await LinesAsync(
                $"SELECT OutputCode, Value, PartState FROM rpt.v_CalculationResultByPermit WHERE DocumentId = {kit.DocumentId} AND SourceRowKey = N'R1' ORDER BY OutputCode, PartNo"));
            foreach (var view in new[] { "v_DocumentNumbersByPermit", "v_DocumentCellsByPermit" })
            {
                Assert.Empty(await LinesAsync($"SELECT RowKey FROM rpt.{view} WHERE DocumentId = {kit.DocumentId} AND ColumnCode = N'RES'"));
            }

            Assert.Equal([$"{kit.A}|1|1|4|1|Valid", $"{kit.B}|1|2|6|1|Valid"], await CalcAsync(kit, "R1"));
        }
    }

    /// <summary>
    /// The same after the whole document moved to version 2, a year sheet where the table is T2 and has the months; in version 1 its rows have none.
    /// A data set that names the table as version 1 does finds the months of version 2.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F309")]
    [InlineData("T", "PERMIT")]
    [InlineData("T2", "PERMIT2")]
    public async Task A_data_set_finds_the_month_of_the_row_under_the_old_name_of_the_table(string table, string column)
    {
        var kit = await CalculatedAsync();
        await MoveAsync(kit, "T2");
        var moved = Convert.ToInt32(Assert.Single(await QueryAsync($"SELECT DISTINCT TableDefId FROM doc.PermitSegment WHERE DocumentId = {kit.DocumentId} AND TableDefId IS NOT NULL"))[0], CultureInfo.InvariantCulture);
        await YearRowsAsync(kit, moved);
        await QueryAsync($"""
            SET XACT_ABORT ON; BEGIN TRANSACTION;
            UPDATE x SET TemplateVersionId = (SELECT s.TemplateVersionId FROM cfg.SheetDef AS s JOIN cfg.TableDef AS t ON t.SheetDefId = s.Id WHERE t.Id = {moved})
              FROM doc.ProjectTemplateVersion AS x JOIN doc.Document AS d ON d.ProjectId = x.ProjectId WHERE d.Id = {kit.DocumentId} AND x.FromPeriodKey = {Period};
            UPDATE doc.TableInstance SET TableDefId = {moved} WHERE PeriodKey = {Period} AND Id = {instances[kit.T]};
            UPDATE v SET TableDefId = {moved}, ColumnDefId = c2.Id
              FROM doc.CellValue AS v JOIN doc.TableRow AS r ON r.PeriodKey = v.PeriodKey AND r.Id = v.TableRowId
              JOIN cfg.ColumnDef AS c ON c.Id = v.ColumnDefId
              JOIN cfg.ColumnDef AS c2 ON c2.TableDefId = {moved} AND c2.Code = CASE WHEN c.Code = N'PERMIT' THEN N'PERMIT2' ELSE c.Code END
             WHERE r.PeriodKey = {Period} AND r.TableInstanceId = {instances[kit.T]};
            COMMIT;
            """);
        string[] expected = [$"R1|{kit.B}", $"R2|{kit.A}", $"R3|{kit.B}"];

        Assert.Equal(expected, await LinesAsync($"SELECT RowKey, PermitId FROM rpt.v_DocumentNumbersByPermit WHERE DocumentId = {kit.DocumentId} AND ColumnCode = N'CALC' ORDER BY RowKey"));
        Assert.Equal(expected, await DatasetPermitsAsync(kit, table, $"{column}_Id", null, ReportDatasetSourceShape.Wide, string.Empty));
    }

    /// <summary>
    /// The price of the key does not follow the number of rows more than the search of one change does: 2,000 rows, 400 of them with a change, in a
    /// template of months, after a move that renamed the column, and in a year sheet with its months in rows.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F309")]
    [Trait("AC", "AC-P")]
    [InlineData("months", 401, 40)]       // measured 20 on SQL Server 2025, 30 on 2019; a scan of the changes for each row adds 16 and more
    [InlineData("moved", 401, 40)]        // 20 and 35
    [InlineData("year rows", 402, 40)]    // 24 on 2025
    public async Task The_permit_of_a_period_costs_a_few_pages_a_row(string template, int withChange, int pagesOfRow)
    {
        var kit = await CalculatedAsync();
        await QueryAsync($"""
            DECLARE @row TABLE (Id bigint NOT NULL, RowKey nvarchar(100) NOT NULL, No int NOT NULL);
            INSERT INTO @row (Id, RowKey, No) SELECT NEXT VALUE FOR doc.TableRowSeq, CONCAT(N'L', n.No), n.No
              FROM (SELECT TOP (2000) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS int) AS No FROM sys.all_columns) AS n;
            INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt) SELECT {Period}, Id, {instances[kit.T]}, RowKey, 10 + No, SYSUTCDATETIME() FROM @row;
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueRegistryEntryId, IsCalculated) SELECT {Period}, Id, {kit.Col["PERMIT"]}, {kit.T}, {kit.A}, 0 FROM @row;
            INSERT INTO doc.PermitSegment (DocumentId, TableDefId, RowKey, ColumnDefId, ValidFrom, RegistryEntryId, CreatedAt, CreatedByUserId)
            SELECT {kit.DocumentId}, {kit.T}, RowKey, {kit.Col["PERMIT"]}, '2026-01-20', {kit.B}, SYSUTCDATETIME(), {kit.UserId} FROM @row WHERE No % 5 = 0;
            """);
        await (template switch { "moved" => MoveAsync(kit, "T"), "year rows" => YearRowsAsync(kit), _ => Task.FromResult(new List<object?[]>()) });
        var plain = await PermitDatasetAsync(kit, "T", "PERMIT_Id", null, ReportDatasetSourceShape.Wide, asOf: null);
        var view = await PermitDatasetAsync(kit, "T", "PERMIT_Id", null, ReportDatasetSourceShape.Wide);

        var (plainPages, _) = await CostAsync(plain, kit);
        var (pages, changed) = await CostAsync(view, kit);

        Assert.Equal(withChange, changed);   // R1 has a change too, and R3 (February) in the year sheet
        Assert.True(pages - plainPages < pagesOfRow * 2003, $"{template}: {pages} pages, as written {plainPages}");
    }

    /// <summary>The pages the whole data set reads, the second time, and how many of its rows have the second permit.</summary>
    private async Task<(long Pages, int Changed)> CostAsync(string view, Kit kit)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        var pages = 0L;
        connection.InfoMessage += (_, message) => pages += Regex.Matches(message.Message, "logical reads ([0-9]+)").Sum(m => long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
        var changed = 0;
        for (var time = 0; time < 2; time++)
        {
            pages = 0;
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 300;
            command.CommandText = $"SET STATISTICS IO ON; SELECT SUM(CASE WHEN Permit = {kit.B} THEN 1 ELSE 0 END) FROM rpt.[{view}] WHERE _DocumentId = {kit.DocumentId}";
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            changed = reader.GetInt32(0);
            while (await reader.NextResultAsync())
            {
                // The pages come as messages after the rows.
            }
        }

        return (pages, changed);
    }

    /// <summary>What a move from February to version 2 leaves: January on version 1, the changes of the permits under the column of version 2.</summary>
    private Task<List<object?[]>> MoveAsync(Kit kit, string tableNow)
        => QueryAsync($"""
            SET XACT_ABORT ON; BEGIN TRANSACTION;
            DECLARE @at datetime2(3) = '2026-01-10', @old int, @template int, @version int, @sheet int, @table int, @permit int, @project int;
            SELECT @old = s.TemplateVersionId, @template = v.TemplateId
              FROM cfg.TableDef AS t JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId WHERE t.Id = {kit.T};
            SELECT @project = ProjectId FROM doc.Document WHERE Id = {kit.DocumentId};
            INSERT INTO cfg.TemplateVersion (TemplateId, Version, Status, CreatedAt, CreatedByUserId, Layout) VALUES (@template, N'2', 0, @at, 1, 0); SET @version = SCOPE_IDENTITY();
            INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal) VALUES (@version, N'S', N'{"{}"}', 1); SET @sheet = SCOPE_IDENTITY();
            INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode) SELECT @sheet, N'{tableNow}', NameL10n, Ordinal, LayoutKind, RowMode FROM cfg.TableDef WHERE Id = {kit.T};
            SET @table = SCOPE_IDENTITY();
            INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType, LookupRegistryDefId, IsMonthColumn, MonthNumber)
            SELECT @table, CASE WHEN Code = N'PERMIT' THEN N'PERMIT2' ELSE Code END, HeaderL10n, Ordinal, DataType, LookupRegistryDefId, IsMonthColumn, MonthNumber FROM cfg.ColumnDef WHERE TableDefId = {kit.T};
            SELECT @permit = Id FROM cfg.ColumnDef WHERE TableDefId = @table AND Code = N'PERMIT2';
            UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = @at, PublishedByUserId = 1 WHERE Id = @version;
            INSERT INTO cfg.ColumnRename (FromColumnDefId, ToColumnDefId, IsLegacyGlobal) VALUES ({kit.Col["PERMIT"]}, @permit, 0);
            INSERT INTO cfg.ColumnRenameProject (FromColumnDefId, ToColumnDefId, ProjectId) VALUES ({kit.Col["PERMIT"]}, @permit, @project);
            INSERT INTO doc.ProjectTemplateVersion (ProjectId, FromPeriodKey, TemplateVersionId, TemplateId)
            SELECT @project, n.FromKey, n.VersionId, @template FROM (VALUES ({Period}, @old), ({Period + 1}, @version)) AS n (FromKey, VersionId)
             WHERE NOT EXISTS (SELECT 1 FROM doc.ProjectTemplateVersion AS x WHERE x.ProjectId = @project AND x.FromPeriodKey = n.FromKey);
            UPDATE doc.ProjectTemplate SET CurrentTemplateVersionId = @version WHERE ProjectId = @project AND TemplateId = @template;
            UPDATE doc.Project SET TemplateVersionId = @version WHERE Id = @project;
            UPDATE doc.PermitSegment SET TableDefId = @table, ColumnDefId = @permit WHERE DocumentId = {kit.DocumentId} AND ColumnDefId = {kit.Col["PERMIT"]};
            COMMIT;
            """);

    /// <summary>The template becomes one of a year with its months in rows: R1 - March, R2 - none, R3 - February.</summary>
    private Task<List<object?[]>> YearRowsAsync(Kit kit, int? tableOfYear = null)
        => QueryAsync($"""
            DECLARE @project int = (SELECT ProjectId FROM doc.Document WHERE Id = {kit.DocumentId});
            INSERT INTO doc.Period (ProjectId, PeriodKey, Sequence, PeriodStart, PeriodEnd, State, ComputedOpenAt, ComputedGraceAt, ComputedCloseAt, StateChangedAt)
            SELECT p.ProjectId, m.PeriodKey, m.No, m.F, m.T, p.State, p.ComputedOpenAt, p.ComputedGraceAt, p.ComputedCloseAt, p.StateChangedAt
              FROM doc.Period AS p CROSS JOIN (VALUES ({Period + 1}, 2, '20260201', '20260228'), ({Period + 2}, 3, '20260301', '20260331')) AS m (PeriodKey, No, F, T)
             WHERE p.ProjectId = @project AND p.PeriodKey = {Period};
            DECLARE @version int = (SELECT s.TemplateVersionId FROM cfg.SheetDef AS s JOIN cfg.TableDef AS t ON t.SheetDefId = s.Id WHERE t.Id = {tableOfYear ?? kit.T});
            UPDATE cfg.TemplateVersion SET Layout = 1, Status = 0 WHERE Id = @version;  -- a published version takes no new rows
            INSERT INTO cfg.RowDef (TableDefId, RowKey, Ordinal, LabelL10n, RowKind, MonthNumber)
            VALUES ({tableOfYear ?? kit.T}, N'R1', 1, N'{"{}"}', 1, 3), ({tableOfYear ?? kit.T}, N'R2', 2, N'{"{}"}', 1, NULL), ({tableOfYear ?? kit.T}, N'R3', 3, N'{"{}"}', 1, 2);
            UPDATE cfg.TemplateVersion SET Status = 1 WHERE Id = @version;
            """);

    /// <summary>Row and permit, as a new data set over the table gives them for the document.</summary>
    private async Task<List<string>> DatasetPermitsAsync(Kit kit, string table, string key, string? from, ReportDatasetSourceShape shape, string where)
    {
        var view = await PermitDatasetAsync(kit, table, key, from, shape);
        return await LinesAsync($"SELECT _RowKey, Permit FROM rpt.[{view}] WHERE _DocumentId = {kit.DocumentId}{where} ORDER BY _RowKey");
    }

    private async Task<string> PermitDatasetAsync(Kit kit, string table, string key, string? from, ReportDatasetSourceShape shape, string? asOf = DatasetJoinKey.AsOfPeriodEnd)
    {
        var codes = Assert.Single(await QueryAsync($"""
            SELECT t.Code, y.Code FROM cfg.TableDef AS d JOIN cfg.SheetDef AS s ON s.Id = d.SheetDefId JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
              JOIN cfg.Template AS t ON t.Id = v.TemplateId
              JOIN dic.RegistryEntry AS e ON e.Id = {kit.A} JOIN cfg.PermitTypeDef AS y ON y.HeaderRegistryDefId = e.RegistryDefId
             WHERE d.Id = {kit.T}
            """));
        var (template, permitType) = ((string)codes[0]!, (string)codes[1]!);
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(300);
        foreach (var version in await QueryAsync($"SELECT v.Id FROM cfg.TemplateVersion AS v JOIN cfg.Template AS t ON t.Id = v.TemplateId WHERE t.Code = N'{template}' ORDER BY v.Id"))
        {
            await new ReportViewGenerator(db).GenerateAsync((int)version[0]!, default);
        }

        var generator = new ReportDatasetViewGenerator(db);
        await generator.GenerateRegistryViewsAsync(null, default);
        await generator.GenerateHeaderViewsAsync(null, default);

        var code = "Pk" + Guid.NewGuid().ToString("N")[..10];
        var source = new DatasetSourceSpec(
            null, template, "S", table, shape, null, null, null, null, null,
            new Dictionary<string, DatasetMapSpec> { ["Permit"] = new(ReportDatasetMapKind.Column, Column: "_EntryId", Join: "permit") },
            [new("permit", ReportDatasetJoinKind.PermitHeader, new DatasetJoinTarget(PermitType: permitType), [new(key, "_EntryId", from, asOf)])]);
        var spec = new ReportDatasetSpec(
            ReportDatasetSpec.CurrentSchema, code, new Dictionary<string, string> { ["en"] = code }, null, null, [new("Permit", ReportDatasetColumnKind.Key)], [source]);
        var store = new ReportDatasetStore(db);
        var id = (await store.CreateAsync(spec, Now, default))!.Value;
        var draft = await store.GetDraftAsync(id, default);
        Assert.NotNull(await store.PublishDraftAsync(id, draft!.RowVersion, kit.UserId, "test", Now, default));
        var result = Assert.Single(await generator.GenerateAsync(id, default));
        Assert.True(result.Action == "Created", $"{result.Action}: {result.Warning}");
        return result.ViewName;
    }
}
