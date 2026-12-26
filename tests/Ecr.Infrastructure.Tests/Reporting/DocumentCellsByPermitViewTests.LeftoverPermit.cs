using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// F229: in a year layout the permit column belongs to the first month, and a permit left in a later month is on no page. A report does not name it either,
/// neither for that month nor for a row whose own month has no permit. In a layout by month each month has its own permit, and a month without one takes that of the year.
/// </summary>
public sealed partial class DocumentCellsByPermitViewTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F229")]
    [InlineData(1, "R1 9 A; R2 3 none", "R1 100 A; R2 30 none")]
    [InlineData(0, "R1 9 B; R2 3 B", "R1 100 B; R2 30 B")]
    public async Task A_permit_left_in_a_later_month_counts_only_where_the_month_owns_it(int layout, string numbers, string results)
    {
        const int february = Period + 1;
        var kit = await BuildAsync(Guid.NewGuid().ToString("N")[..8].ToUpperInvariant());
        var first = await RowAsync(kit, kit.T, "R1", 1);
        await CellAsync(kit.T, first, kit.Col["PERMIT"], permit: kit.A);
        var second = await RowAsync(kit, kit.T, "R2", 2);
        await CellAsync(kit.T, second, kit.Col["Q"], 3m);
        await using (var db = sql.CreateContext())
        {
            var project = await db.Documents.Where(document => document.Id == kit.DocumentId).Select(document => document.ProjectId).SingleAsync();
            db.Periods.Add(new Period(project, new PeriodKey(february), 2, new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 28)));
            await db.SaveChangesAsync();
        }

        // February: a number of its own column in R1, and in both rows a permit B that a year layout keeps, but shows nowhere.
        await QueryAsync($"""
            DECLARE @project int = (SELECT ProjectId FROM doc.Document WHERE Id = {kit.DocumentId}), @tag nvarchar(8) = LEFT(CONVERT(nvarchar(36), NEWID()), 8),
                    @instance bigint = NEXT VALUE FOR doc.TableInstanceSeq, @version int, @january bigint, @february bigint;
            DECLARE @r1 bigint = NEXT VALUE FOR doc.TableRowSeq;
            DECLARE @r2 bigint = NEXT VALUE FOR doc.TableRowSeq;
            UPDATE v SET Layout = {layout} FROM cfg.TemplateVersion AS v JOIN cfg.SheetDef AS s ON s.TemplateVersionId = v.Id
              JOIN cfg.TableDef AS t ON t.SheetDefId = s.Id WHERE t.Id = {kit.T};
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            VALUES ({february}, @instance, {kit.DocumentId}, {kit.T}, '2026-01-10', '2026-01-10');
            INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
            VALUES ({february}, @r1, @instance, N'R1', 1, '2026-01-10'), ({february}, @r2, @instance, N'R2', 2, '2026-01-10');
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueRegistryEntryId)
            VALUES ({february}, @r1, {kit.Col["M02"]}, {kit.T}, 9, NULL), ({february}, @r1, {kit.Col["PERMIT"]}, {kit.T}, NULL, {kit.B}),
                   ({february}, @r2, {kit.Col["PERMIT"]}, {kit.T}, NULL, {kit.B});
            INSERT INTO calc.Methodology (Code, NameL10n) VALUES (CONCAT(N'L', @tag), N'{"{}"}');
            INSERT INTO calc.MethodologyVersion (MethodologyId, Version, Level, Status, CreatedAt, CreatedByUserId) VALUES (SCOPE_IDENTITY(), N'1', 0, 0, '2026-01-10', 1);
            SET @version = SCOPE_IDENTITY();
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            VALUES (@project, {Period}, {kit.DocumentId}, N'Current', '2026-01-10', '2026-01-10');
            SET @january = SCOPE_IDENTITY();
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            VALUES (@project, {february}, {kit.DocumentId}, N'Current', '2026-01-10', '2026-01-10');
            SET @february = SCOPE_IDENTITY();
            INSERT INTO calc.CalculationResult (Id, PeriodKey, CalculationRunId, MethodologyVersionId, DocumentId, TableInstanceId, SourceRowKey, OutputCode, Value, UnitId)
            SELECT NEXT VALUE FOR calc.CalculationResultSeq, x.PeriodKey, x.RunId, @version, {kit.DocumentId}, x.InstanceId, x.RowKey, N'OUT', x.Value, (SELECT MIN(Id) FROM uom.Unit)
              FROM (VALUES ({february}, @february, @instance, N'R1', 100), ({Period}, @january, CAST({instances[kit.T]} AS bigint), N'R2', 30)) AS x (PeriodKey, RunId, InstanceId, RowKey, Value);
            """);

        async Task<string> ReadAsync(string view, string row, string value)
            => string.Join("; ", await LinesAsync($"""
                SELECT CONCAT({row}, N' ', CAST({value} AS int), N' ', CASE PermitId WHEN {kit.A} THEN N'A' WHEN {kit.B} THEN N'B' ELSE N'none' END)
                  FROM {view} WHERE DocumentId = {kit.DocumentId} ORDER BY {row}
                """));

        async Task CheckAsync()
        {
            Assert.Equal(numbers, await ReadAsync("rpt.v_DocumentCellsByPermit", "RowKey", "ValueNumeric"));
            Assert.Equal(results, await ReadAsync("rpt.v_CalculationResult", "SourceRowKey", "Value"));
        }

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
    }
}
