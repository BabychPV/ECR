using System.Globalization;
using Ecr.Domain.Entities.Documents;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// F171: a report by permit gets calculated numbers too - those of template formulas in <c>rpt.v_DocumentNumbersByPermit</c>, results of
/// methodologies with their permit in <c>rpt.v_CalculationResult</c>. A calculated number is never divided: whole to the permit of the last day.
/// </summary>
public sealed partial class DocumentCellsByPermitViewTests
{
    /// <summary>
    /// The permit changes inside January (R1) and in February (R3). Typed numbers follow their parts, formulas the last day of their own month, and
    /// the sum over the permits is that of the table. The earlier view gives what it gave: typed numbers only.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F171")]
    public async Task Formula_numbers_go_whole_to_the_permit_of_the_last_day_and_the_sum_stays()
    {
        var kit = await CalculatedAsync();
        var (a, b) = (kit.A, kit.B);

        Assert.Equal(
            [
                $"R1|CALC|6||Common|{b}|0|10", $"R1|Q|2||Common|{a}|1|1.5", $"R1|Q|2||Common|{b}|1|2.5", $"R2|CALC|6||Common|{a}|0|20",
                $"R2|M02|2|2|Month|{a}|0|2", $"R3|CALC|6||Common|{a}|0|5", $"R3|CF_M03|6|3|Month|{b}|0|7",
            ],
            await LinesAsync($"""
                SELECT RowKey, ColumnCode, DataType, ColumnMonth, ColumnKind, PermitId, IsPart, ValueNumeric FROM rpt.v_DocumentNumbersByPermit
                 WHERE DocumentId = {kit.DocumentId} ORDER BY RowKey, ColumnCode, PartNo
                """));
        Assert.Equal(
            [$"{a}|28.5", $"{b}|19.5"],
            await LinesAsync($"SELECT PermitId, SUM(ValueNumeric) FROM rpt.v_DocumentNumbersByPermit WHERE DocumentId = {kit.DocumentId} GROUP BY PermitId ORDER BY PermitId"));
        Assert.Equal(["48"], await LinesAsync($"SELECT SUM(ValueNumeric) FROM rpt.v_DocumentCells WHERE DocumentId = {kit.DocumentId}"));

        Assert.Equal(
            [$"R1|Q|{a}|1.5", $"R1|Q|{b}|2.5", $"R2|M02|{a}|2"],
            await LinesAsync($"SELECT RowKey, ColumnCode, PermitId, ValueNumeric FROM rpt.v_DocumentCellsByPermit WHERE DocumentId = {kit.DocumentId} ORDER BY RowKey, ColumnCode, PartNo"));
    }

    /// <summary>
    /// A result has the permit its row (or the header, for a table without permits in its rows) had on the last day of the month, also where the
    /// permit stands in another month of the year, and also from the archive. A result whose place is not known has none; no result is lost or doubled.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F171")]
    public async Task A_result_has_the_permit_of_the_last_day_of_its_month()
    {
        var kit = await CalculatedAsync();
        await RowAsync(kit, kit.H, "H1", 1);
        await using (var db = sql.CreateContext())
        {
            db.DocumentHeaderValues.Add(new DocumentHeaderValue(kit.DocumentId, kit.HeaderField, new DocumentHeaderValueData { ValueRegistryEntryId = kit.A }));
            db.PermitSegments.Add(PermitSegment.ForHeader(kit.DocumentId, kit.HeaderField, new DateOnly(2026, 1, 10), kit.B, kit.UserId, Now));
            await db.SaveChangesAsync();
        }

        await QueryAsync($"""
            DECLARE @project int = (SELECT ProjectId FROM doc.Document WHERE Id = {kit.DocumentId}), @tag nvarchar(8) = LEFT(CONVERT(nvarchar(36), NEWID()), 8),
                    @unit int = (SELECT MIN(Id) FROM uom.Unit), @version int, @january bigint, @february bigint, @later bigint = NEXT VALUE FOR doc.TableInstanceSeq;
            INSERT INTO calc.Methodology (Code, NameL10n) VALUES (CONCAT(N'M', @tag), N'{"{}"}');
            INSERT INTO calc.MethodologyVersion (MethodologyId, Version, Level, Status, CreatedAt, CreatedByUserId) VALUES (SCOPE_IDENTITY(), N'1', 0, 0, '2026-01-10', 1);
            SET @version = SCOPE_IDENTITY();
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            VALUES (@project, {Period}, {kit.DocumentId}, N'Current', '2026-01-10', '2026-01-10');
            SET @january = SCOPE_IDENTITY();
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            VALUES (@project, {Period + 1}, {kit.DocumentId}, N'Current', '2026-01-10', '2026-01-10');
            SET @february = SCOPE_IDENTITY();
            -- February has the rows and no permits of its own.
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            VALUES ({Period + 1}, @later, {kit.DocumentId}, {kit.T}, '2026-01-10', '2026-01-10');
            INSERT INTO calc.CalculationResult (Id, PeriodKey, CalculationRunId, MethodologyVersionId, DocumentId, TableInstanceId, SourceRowKey, OutputCode, Value, UnitId)
            SELECT NEXT VALUE FOR calc.CalculationResultSeq, x.PeriodKey, x.RunId, @version, {kit.DocumentId}, x.InstanceId, x.RowKey, N'OUT', x.Value, @unit
              FROM (VALUES ({Period}, @january, CAST({instances[kit.T]} AS bigint), N'R1', 100), ({Period}, @january, {instances[kit.T]}, N'R2', 30),
                           ({Period}, @january, {instances[kit.T]}, N'R3', 5), ({Period}, @january, {instances[kit.H]}, N'H1', 8), ({Period}, @january, NULL, N'R1', 1),
                           ({Period + 1}, @february, @later, N'R2', 31), ({Period + 1}, @february, @later, N'R3', 6)) AS x (PeriodKey, RunId, InstanceId, RowKey, Value);
            """);

        var (a, b) = (kit.A, kit.B);
        var codes = (await QueryAsync($"SELECT Code FROM dic.RegistryEntry WHERE Id IN ({a}, {b}) ORDER BY Id")).Select(r => (string)r[0]!).ToArray();
        string[] expected =
        [
            "1||||", $"5|{a}|{codes[0]}|{codes[0]}|row", $"6|{b}|{codes[1]}|{codes[1]}|row", $"8|{b}|{codes[1]}|{codes[1]}|header",
            $"30|{a}|{codes[0]}|{codes[0]}|row", $"31|{a}|{codes[0]}|{codes[0]}|row", $"100|{b}|{codes[1]}|{codes[1]}|row",
        ];
        Task<List<string>> ReadAsync()
            => LinesAsync($"SELECT Value, PermitId, PermitEntryCode, PermitNumber, PermitSource FROM rpt.v_CalculationResult WHERE DocumentId = {kit.DocumentId} ORDER BY Value");

        Assert.Equal(expected, await ReadAsync());
        try
        {
            await CopyToArchiveAsync(kit);
            Assert.Equal(expected, await ReadAsync());
            await RemoveLiveAsync(kit);
            Assert.Equal(expected, await ReadAsync());
        }
        finally
        {
            await RemoveArchivedAsync(kit);
        }
    }

    /// <summary>
    /// A formula number of a year sheet without a month is stored in more than one month and belongs to the year: once, under the first month, with
    /// the permit of the last day of that month. An older layout keeps the number of each month.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F171")]
    [InlineData(1, "A 7")]
    [InlineData(0, "A 7; B 8")]
    public async Task A_formula_number_common_to_the_year_stands_once_under_the_first_month(int layout, string expected)
    {
        const int february = Period + 1;
        var kit = await BuildAsync(Guid.NewGuid().ToString("N")[..8].ToUpperInvariant());
        var january = await RowAsync(kit, kit.T, "R7", 7);
        await CellAsync(kit.T, january, kit.Col["PERMIT"], permit: kit.A);
        await CellAsync(kit.T, january, kit.Col["CALC"], 7m, calculated: true);
        await SegmentAsync(kit, kit.T, "R7", new DateOnly(2026, 2, 15), kit.B);
        await ExecuteAsync($"""
            DECLARE @instance bigint = NEXT VALUE FOR doc.TableInstanceSeq, @row bigint = NEXT VALUE FOR doc.TableRowSeq;
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            VALUES ({february}, @instance, {kit.DocumentId}, {kit.T}, '2026-01-10', '2026-01-10');
            INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt) VALUES ({february}, @row, @instance, N'R7', 7, '2026-01-10');
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
            VALUES ({february}, @row, {kit.Col["CALC"]}, {kit.T}, 8, 1);
            UPDATE v SET Layout = {layout} FROM cfg.TemplateVersion AS v JOIN cfg.SheetDef AS s ON s.TemplateVersionId = v.Id
              JOIN cfg.TableDef AS t ON t.SheetDefId = s.Id WHERE t.Id = {kit.T};
            """);

        var shown = await LinesAsync($"""
            SELECT CONCAT(CASE PermitId WHEN {kit.A} THEN N'A' WHEN {kit.B} THEN N'B' END, N' ', CAST(ValueNumeric AS int))
              FROM rpt.v_DocumentNumbersByPermit WHERE DocumentId = {kit.DocumentId} AND ColumnCode = N'CALC' ORDER BY PeriodKey
            """);
        Assert.Equal(expected, string.Join("; ", shown));
        Assert.Empty(await LinesAsync($"SELECT 1 FROM rpt.v_DocumentCellsByPermit WHERE DocumentId = {kit.DocumentId}"));
    }

    /// <summary>A copy of a sheet has rows with the same keys and permits of its own: neither the original's permit nor its change reaches the copy.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F171")]
    public async Task Calculated_numbers_of_a_copy_take_the_permit_of_the_copy()
    {
        var kit = await BuildAsync(Guid.NewGuid().ToString("N")[..8].ToUpperInvariant());
        var original = await RowAsync(kit, kit.T, "R1", 1);
        await CellAsync(kit.T, original, kit.Col["PERMIT"], permit: kit.A);
        await CellAsync(kit.T, original, kit.Col["CALC"], 10m, calculated: true);
        long copyId;
        await using (var db = sql.CreateContext())
        {
            var sheetId = await db.TableDefs.Where(table => table.Id == kit.T).Select(table => table.SheetDefId).SingleAsync();
            var sheet = new DocumentSheet(kit.DocumentId, sheetId);
            db.DocumentSheets.Add(sheet);
            await db.SaveChangesAsync();
            var copy = sheet.CreateCopy(2);
            db.DocumentSheets.Add(copy);
            await db.SaveChangesAsync();
            copyId = copy.Id;
            // The change of the 10th is the copy's; the original keeps A.
            db.PermitSegments.Add(PermitSegment.ForRow(kit.DocumentId, kit.T, copyId, "R1", kit.Col["PERMIT"], new DateOnly(2026, 1, 10), kit.B, kit.UserId, Now));
            await db.SaveChangesAsync();
        }

        await ExecuteAsync($"""
            DECLARE @project int = (SELECT ProjectId FROM doc.Document WHERE Id = {kit.DocumentId}), @tag nvarchar(8) = LEFT(CONVERT(nvarchar(36), NEWID()), 8),
                    @instance bigint = NEXT VALUE FOR doc.TableInstanceSeq, @row bigint = NEXT VALUE FOR doc.TableRowSeq, @version int, @run bigint;
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
            VALUES ({Period}, @instance, {kit.DocumentId}, {kit.T}, '2026-01-10', '2026-01-10', {copyId});
            INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt) VALUES ({Period}, @row, @instance, N'R1', 1, '2026-01-10');
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
            VALUES ({Period}, @row, {kit.Col["CALC"]}, {kit.T}, 20, 1);
            INSERT INTO calc.Methodology (Code, NameL10n) VALUES (CONCAT(N'C', @tag), N'{"{}"}');
            INSERT INTO calc.MethodologyVersion (MethodologyId, Version, Level, Status, CreatedAt, CreatedByUserId) VALUES (SCOPE_IDENTITY(), N'1', 0, 0, '2026-01-10', 1);
            SET @version = SCOPE_IDENTITY();
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            VALUES (@project, {Period}, {kit.DocumentId}, N'Current', '2026-01-10', '2026-01-10');
            SET @run = SCOPE_IDENTITY();
            INSERT INTO calc.CalculationResult (Id, PeriodKey, CalculationRunId, MethodologyVersionId, DocumentId, TableInstanceId, SourceRowKey, OutputCode, Value, UnitId)
            SELECT NEXT VALUE FOR calc.CalculationResultSeq, {Period}, @run, @version, {kit.DocumentId}, x.InstanceId, N'R1', N'OUT', x.Value, (SELECT MIN(Id) FROM uom.Unit)
              FROM (VALUES (CAST({instances[kit.T]} AS bigint), 100), (@instance, 200)) AS x (InstanceId, Value);
            """);

        Assert.Equal(
            [$"10|1|{kit.A}", $"20|2|{kit.B}"],
            await LinesAsync($"SELECT ValueNumeric, SheetCopyOrdinal, PermitId FROM rpt.v_DocumentNumbersByPermit WHERE DocumentId = {kit.DocumentId} ORDER BY ValueNumeric"));
        Assert.Equal(
            [$"100|1|{kit.A}", $"200|2|{kit.B}"],
            await LinesAsync($"SELECT Value, SheetCopyOrdinal, PermitId FROM rpt.v_CalculationResult WHERE DocumentId = {kit.DocumentId} ORDER BY Value"));
    }

    /// <summary>
    /// R1: A, from 15.01 B, a typed 4 divided 1.5 and 2.5. R2: A. R3: A, from 10.02 B, with a formula of January and one of March.
    /// </summary>
    private async Task<Kit> CalculatedAsync()
    {
        var kit = await BuildAsync(Guid.NewGuid().ToString("N")[..8].ToUpperInvariant());
        var rows = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (key, ordinal) in new[] { ("R1", 1), ("R2", 2), ("R3", 3) })
        {
            rows[key] = await RowAsync(kit, kit.T, key, ordinal);
            await CellAsync(kit.T, rows[key], kit.Col["PERMIT"], permit: kit.A);
        }

        await SegmentAsync(kit, kit.T, "R1", new DateOnly(2026, 1, 15), kit.B);
        await SegmentAsync(kit, kit.T, "R3", new DateOnly(2026, 2, 10), kit.B);
        await CellAsync(kit.T, rows["R1"], kit.Col["Q"], 4m);
        await PartsAsync(kit, kit.T, "R1", kit.Col["Q"], Period,
            (kit.A, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 14), 1.5m), (kit.B, new DateOnly(2026, 1, 15), new DateOnly(2026, 1, 31), 2.5m));
        await CellAsync(kit.T, rows["R2"], kit.Col["M02"], 2m);
        await CellAsync(kit.T, rows["R1"], kit.Col["CALC"], 10m, calculated: true);
        await CellAsync(kit.T, rows["R2"], kit.Col["CALC"], 20m, calculated: true);
        await CellAsync(kit.T, rows["R3"], kit.Col["CALC"], 5m, calculated: true);
        await CellAsync(kit.T, rows["R3"], kit.Col["CF_M03"], 7m, calculated: true);
        await ExecuteAsync("EXEC rpt.usp_KeepColumnKinds;");   // as the views of a published version do
        return kit;
    }

    private Task ExecuteAsync(string text) => QueryAsync(text);

    private async Task<List<string>> LinesAsync(string query)
        => [.. (await QueryAsync(query)).Select(row => string.Join('|', row.Select(value => value switch
        {
            null => string.Empty,
            decimal number => number.ToString("0.####", CultureInfo.InvariantCulture),
            bool flag => flag ? "1" : "0",
            _ => Convert.ToString(value, CultureInfo.InvariantCulture),
        })))];
}
