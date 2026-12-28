using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// F200, step 2: <c>rpt.v_CalculationResultByPermit</c> gives a divided result by its parts and any other one whole; the views there were before give
/// the rows they gave, whatever parts of results are stored.
/// </summary>
public sealed partial class DocumentCellsByPermitViewTests
{
    /// <summary>
    /// R1 is divided. R2 of one permit has parts left from an earlier history. R3 has none, R4 lacks the second part, R5 is divided in the column of March.
    /// The sum over all rows is always that of the results: live, in the middle of a transfer and archived. The parts of the March column lie under March,
    /// which is no period of the project; a transfer of a year of quarters or of years leaves them where they were, so the last but one look is without them in the
    /// archive. In the last one no part is there: a year the older version archived after a way back has its parts in doc.* only (runbook 9.1).
    /// </summary>
    [Theory]
    [InlineData(PeriodKind.Monthly, "2026-01-31")]
    [InlineData(PeriodKind.Quarterly, "2026-03-31")]
    [InlineData(PeriodKind.Yearly, "2026-12-31")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F200")]
    public async Task A_divided_result_is_reported_by_its_parts_and_every_other_one_whole(PeriodKind kind, string periodEnd)
    {
        var kit = await CalculatedAsync();
        foreach (var (key, ordinal, change) in new[] { ("R4", 4, new DateOnly(2026, 1, 15)), ("R5", 5, new DateOnly(2026, 3, 15)) })
        {
            await CellAsync(kit.T, await RowAsync(kit, kit.T, key, ordinal), kit.Col["PERMIT"], permit: kit.A);
            await SegmentAsync(kit, kit.T, key, change, kit.B);
        }

        await QueryAsync($"""
            DECLARE @project int = (SELECT ProjectId FROM doc.Document WHERE Id = {kit.DocumentId});
            UPDATE doc.Project SET PeriodKind = {(int)kind} WHERE Id = @project;
            UPDATE doc.Period SET PeriodEnd = '{periodEnd}' WHERE ProjectId = @project;
            """);

        var methodologyId = await StoredResultsAsync(kit);
        var before = await EarlierViewsAsync(kit);
        Assert.All(await ByPermitAsync(kit), line => Assert.EndsWith("|None", line, StringComparison.Ordinal));

        var (a, b) = (kit.A, kit.B);
        var ofR3 = kind == PeriodKind.Monthly ? a : b;   // it changes in February
        await PartsAsync(kit, kit.T, "R1", kit.Col["RES"], Period,
            (a, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 14), 0.0000000000000001m), (b, new DateOnly(2026, 1, 15), new DateOnly(2026, 1, 31), 99.9999999999999999m));
        await PartsAsync(kit, kit.T, "R2", kit.Col["RES"], Period,
            (a, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 14), 10m), (b, new DateOnly(2026, 1, 15), new DateOnly(2026, 1, 31), 20m));
        await PartsAsync(kit, kit.T, "R4", kit.Col["RES"], Period, (a, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 14), -8m));
        await PartsAsync(kit, kit.T, "R5", kit.Col["RS_M03"], Period + 2,
            (a, new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 14), 4m), (b, new DateOnly(2026, 3, 15), new DateOnly(2026, 3, 31), 5m));
        await NameResultAsync(kit, methodologyId);

        string[] expected =
        [
            $"R1|{a}|0.0000000000000001|1|100.0000000000000000|Valid", $"R1|{b}|99.9999999999999999|2|100.0000000000000000|Valid",
            $"R2|{a}|30.0000000000000000||30.0000000000000000|None", $"R3|{ofR3}|5.0000000000000000||5.0000000000000000|None",
            $"R4|{b}|-8.0000000000000000||-8.0000000000000000|OutOfDate",
            $"R5|{a}|4.0000000000000000|1|9.0000000000000000|Valid", $"R5|{b}|5.0000000000000000|2|9.0000000000000000|Valid",
        ];
        Assert.Equal(expected, await ByPermitAsync(kit));
        Assert.Equal(before, await EarlierViewsAsync(kit));
        try
        {
            await CopyToArchiveAsync(kit);
            Assert.Equal(expected, await ByPermitAsync(kit));
            await RemoveLiveAsync(kit);
            Assert.Equal(expected, await ByPermitAsync(kit));
            Assert.Equal(before.Count, (await EarlierViewsAsync(kit)).Count);

            foreach (var month in new[] { Period + 2, Period })
            {
                await QueryAsync($"""
                    INSERT INTO doc.CellPermitPart (PeriodKey, DocumentId, TableDefId, SheetCopyId, RowKey, ColumnDefId, PartNo, RegistryEntryId, DayFrom, DayTo,
                                                    ValueNumeric, MethodologyId, OutputCode, SubstanceEntryId)
                    SELECT PeriodKey, DocumentId, TableDefId, SheetCopyId, RowKey, ColumnDefId, PartNo, RegistryEntryId, DayFrom, DayTo, ValueNumeric,
                           MethodologyId, OutputCode, SubstanceEntryId
                      FROM arc.CellPermitPart WHERE DocumentId = {kit.DocumentId} AND PeriodKey = {month};
                    DELETE FROM arc.CellPermitPart WHERE DocumentId = {kit.DocumentId} AND PeriodKey = {month};
                    """);
                Assert.Equal(expected, await ByPermitAsync(kit));
            }
        }
        finally
        {
            await RemoveArchivedAsync(kit);
        }
    }

    /// <summary>
    /// F05: a year layout keeps a table without months in its columns once, in January, and the month of a row says where its number is divided. R3 is of
    /// February: its parts lie under February and divide the result of January. R1 is of March: parts under January, where its permit changes, are not of it.
    /// An undivided result has the permit of the last day of that month, the same one as a number of a formula in the same row.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F200")]
    [Trait("Finding", "F05")]
    public async Task A_result_kept_once_a_year_belongs_to_the_month_of_its_row()
    {
        var kit = await CalculatedAsync();
        var methodologyId = await StoredResultsAsync(kit);
        var (a, b) = (kit.A, kit.B);
        Assert.Equal([$"R1|{b}", $"R2|{a}", $"R3|{a}"], await OwnersAsync());
        await QueryAsync($"""
            DECLARE @project int = (SELECT ProjectId FROM doc.Document WHERE Id = {kit.DocumentId});
            INSERT INTO doc.Period (ProjectId, PeriodKey, Sequence, PeriodStart, PeriodEnd, State, ComputedOpenAt, ComputedGraceAt, ComputedCloseAt, StateChangedAt)
            SELECT p.ProjectId, m.PeriodKey, m.No, m.F, m.T, p.State, p.ComputedOpenAt, p.ComputedGraceAt, p.ComputedCloseAt, p.StateChangedAt
              FROM doc.Period AS p CROSS JOIN (VALUES ({Period + 1}, 2, '20260201', '20260228'), ({Period + 2}, 3, '20260301', '20260331')) AS m (PeriodKey, No, F, T)
             WHERE p.ProjectId = @project AND p.PeriodKey = {Period};
            DECLARE @version int = (SELECT s.TemplateVersionId FROM cfg.SheetDef AS s JOIN cfg.TableDef AS t ON t.SheetDefId = s.Id WHERE t.Id = {kit.T});
            UPDATE cfg.TemplateVersion SET Layout = 1, Status = 0 WHERE Id = @version;  -- a published version takes no new rows
            UPDATE cfg.TableDef SET LayoutKind = 3 WHERE Id = {kit.T};
            INSERT INTO cfg.RowDef (TableDefId, RowKey, Ordinal, LabelL10n, RowKind, MonthNumber)
            VALUES ({kit.T}, N'R1', 1, N'{"{}"}', 1, 3), ({kit.T}, N'R2', 2, N'{"{}"}', 1, NULL), ({kit.T}, N'R3', 3, N'{"{}"}', 1, 2);
            UPDATE cfg.TemplateVersion SET Status = 1 WHERE Id = @version;
            """);
        Assert.Equal([$"R1|{b}", $"R2|{a}", $"R3|{b}"], await OwnersAsync());

        await PartsAsync(kit, kit.T, "R3", kit.Col["RES"], Period + 1,
            (a, new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 9), 2m), (b, new DateOnly(2026, 2, 10), new DateOnly(2026, 2, 28), 3m));
        await PartsAsync(kit, kit.T, "R1", kit.Col["RES"], Period,
            (a, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 14), 40m), (b, new DateOnly(2026, 1, 15), new DateOnly(2026, 1, 31), 60m));
        await NameResultAsync(kit, methodologyId);
        string[] expected =
        [
            $"R1|{b}|100.0000000000000000||100.0000000000000000|None", $"R2|{a}|30.0000000000000000||30.0000000000000000|None",
            $"R3|{a}|2.0000000000000000|1|5.0000000000000000|Valid", $"R3|{b}|3.0000000000000000|2|5.0000000000000000|Valid",
        ];
        Assert.Equal(expected, await ByPermitAsync(kit));
        try
        {
            await CopyToArchiveAsync(kit);
            await RemoveLiveAsync(kit);
            Assert.Equal(expected, await ByPermitAsync(kit));
        }
        finally
        {
            await RemoveArchivedAsync(kit);
        }

        // The formula number and the result of a row have one permit.
        async Task<List<string>> OwnersAsync()
        {
            var results = await LinesAsync($"SELECT SourceRowKey, PermitId FROM rpt.v_CalculationResult WHERE DocumentId = {kit.DocumentId} ORDER BY SourceRowKey");
            Assert.Equal(results, await LinesAsync($"SELECT RowKey, PermitId FROM rpt.v_DocumentNumbersByPermit WHERE DocumentId = {kit.DocumentId} AND ColumnCode = N'CALC' ORDER BY RowKey"));
            return results;
        }
    }

    /// <summary>A new number, another methodology or another substance: the parts are not of this result, though they are stored.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F200")]
    [InlineData("UPDATE calc.CalculationResult SET Value = 101", "101.0000000000000000|OutOfDate")]
    [InlineData("UPDATE calc.CalculationResult SET OutputCode = N'OTHER'", "100.0000000000000000|None")]
    [InlineData("UPDATE calc.CalculationResult SET SubstanceEntryId = @entry", "100.0000000000000000|None")]
    public async Task Parts_count_only_for_the_result_they_name(string change, string expected)
    {
        var kit = await CalculatedAsync();
        var methodologyId = await StoredResultsAsync(kit);
        await PartsAsync(kit, kit.T, "R1", kit.Col["RES"], Period,
            (kit.A, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 14), 40m), (kit.B, new DateOnly(2026, 1, 15), new DateOnly(2026, 1, 31), 60m));
        await NameResultAsync(kit, methodologyId);
        Assert.Equal(["40.0000000000000000|Valid", "60.0000000000000000|Valid"], await ReadAsync());

        await QueryAsync($"DECLARE @entry int = {kit.A}; {change} WHERE DocumentId = {kit.DocumentId} AND SourceRowKey = N'R1';");

        Assert.Equal([expected], await ReadAsync());

        Task<List<string>> ReadAsync()
            => LinesAsync($"""
                SELECT CONVERT(nvarchar(60), Value), PartState FROM rpt.v_CalculationResultByPermit
                 WHERE DocumentId = {kit.DocumentId} AND SourceRowKey = N'R1' ORDER BY PartNo
                """);
    }

    /// <summary>
    /// What a number of a methodology adds to saving a division, to the history and to the check: one reading of <see cref="ShownResults.NumbersAsync"/>. It is
    /// counted here with the stores of the application; <c>DocumentPermitHistoryTests</c> holds the three requests to this number.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F200")]
    public async Task Numbers_of_methodologies_take_the_same_commands_for_any_number_of_rows()
    {
        var kit = await CalculatedAsync();
        var methodologyId = await StoredResultsAsync(kit);
        await QueryAsync($"INSERT INTO cfg.CalculationBinding (TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson, IsActive) VALUES ({kit.T}, {kit.Col["RES"]}, {methodologyId}, N'OUT', N'{"{}"}', 1);");
        var rows = (await QueryAsync($"SELECT RowKey, Id FROM doc.TableRow WHERE PeriodKey = {Period} AND TableInstanceId = {instances[kit.T]}"))
            .ToDictionary(r => (string)r[0]!, r => Convert.ToInt64(r[1], System.Globalization.CultureInfo.InvariantCulture), StringComparer.Ordinal);
        using var memory = new MemoryCache(new MemoryCacheOptions());

        await CommandsAsync("R1");   // the list of archived months comes from the memory afterwards
        var one = await CommandsAsync("R1");
        var all = await CommandsAsync("R1", "R2", "R3");

        Assert.Equal((1, 3), (one.Numbers, all.Numbers));
        Assert.True(one.Commands == all.Commands && one.Commands == NumbersCommands, $"{one.Commands} commands for one row, {all.Commands} for three:\n{one.Text}");

        async Task<(int Numbers, int Commands, string Text)> CommandsAsync(params string[] keys)
        {
            var counter = new DbCommandCounter();
            await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
            var table = await db.TableDefs.AsNoTracking().Include(t => t.Columns).SingleAsync(t => t.Id == kit.T);
            var version = await db.SheetDefs.Where(d => d.Id == table.SheetDefId).Select(d => d.TemplateVersionId).SingleAsync();
            var before = counter.Tally.Snapshot().Total;
            var shown = new ShownResults(
                new MethodologyStore(db), new CalculationResultStore(db, new TestClock(new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc))),
                new MonthColumnRouter(db, new ConfigurationBuilder().Build()), new ArchivedCalculationSnapshotStore(db, memory));

            var numbers = await shown.NumbersAsync(
                kit.DocumentId, Period,
                [new ShownTable(new TableInstanceRef(instances[kit.T], kit.DocumentId, kit.T, version, Period), table, keys.ToDictionary(k => k, k => rows[k], StringComparer.Ordinal), [])],
                _ => new HashSet<int> { kit.Col["RES"] }, default);

            var after = counter.Tally.Snapshot();
            return (keys.Count(k => numbers.Find(instances[kit.T], rows[k], kit.Col["RES"]) is not null), after.Total - before, after.Format());
        }
    }

    /// <summary>The bindings with the versions of their methodologies, the approvals that keep older ones, the present run, its results.</summary>
    private const int NumbersCommands = 5;

    private Task<List<string>> ByPermitAsync(Kit kit)
        => LinesAsync($"""
            SELECT SourceRowKey, PermitId, CONVERT(nvarchar(60), Value), PartNo, CONVERT(nvarchar(60), WholeValue), PartState
              FROM rpt.v_CalculationResultByPermit WHERE DocumentId = {kit.DocumentId} ORDER BY SourceRowKey, PartNo
            """);

    /// <summary>The parts of the columns methodologies fill in name the result they divide.</summary>
    private Task<List<object?[]>> NameResultAsync(Kit kit, int methodologyId)
        => QueryAsync($"""
            UPDATE doc.CellPermitPart SET MethodologyId = {methodologyId}, OutputCode = N'OUT'
             WHERE DocumentId = {kit.DocumentId} AND ColumnDefId IN ({kit.Col["RES"]}, {kit.Col["RS_M03"]});
            """);

    /// <summary>Every column of every row the views there were before give for the document.</summary>
    private async Task<List<string>> EarlierViewsAsync(Kit kit)
    {
        var rows = new List<string>();
        foreach (var view in new[] { "v_DocumentCellsByPermit", "v_DocumentNumbersByPermit", "v_CalculationResult" })
        {
            rows.AddRange((await LinesAsync($"SELECT * FROM rpt.{view} WHERE DocumentId = {kit.DocumentId}")).Order(StringComparer.Ordinal));
        }

        return rows;
    }

    /// <summary>One result of January for each row that has one: R1 100, R2 30, R3 5, R4 -8, R5 9 (a row that is not there gives none).</summary>
    private async Task<int> StoredResultsAsync(Kit kit)
        => (int)(await QueryAsync($"""
            DECLARE @project int = (SELECT ProjectId FROM doc.Document WHERE Id = {kit.DocumentId}), @tag nvarchar(8) = LEFT(CONVERT(nvarchar(36), NEWID()), 8),
                    @methodology int, @version int, @run bigint;
            INSERT INTO calc.Methodology (Code, NameL10n) VALUES (CONCAT(N'P', @tag), N'{"{}"}');
            SET @methodology = SCOPE_IDENTITY();
            INSERT INTO calc.MethodologyVersion (MethodologyId, Version, Level, Status, CreatedAt, CreatedByUserId) VALUES (@methodology, N'1', 0, 0, '2026-01-10', 1);
            SET @version = SCOPE_IDENTITY();
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            VALUES (@project, {Period}, {kit.DocumentId}, N'Current', '2026-01-10', '2026-01-10');
            SET @run = SCOPE_IDENTITY();
            INSERT INTO calc.CalculationResult (Id, PeriodKey, CalculationRunId, MethodologyVersionId, DocumentId, TableInstanceId, SourceRowKey, OutputCode, Value, UnitId)
            SELECT NEXT VALUE FOR calc.CalculationResultSeq, {Period}, @run, @version, {kit.DocumentId}, r.TableInstanceId, r.RowKey, N'OUT', x.Value, (SELECT MIN(Id) FROM uom.Unit)
              FROM (VALUES (N'R1', 100), (N'R2', 30), (N'R3', 5), (N'R4', -8), (N'R5', 9)) AS x (RowKey, Value)
              JOIN doc.TableRow AS r ON r.PeriodKey = {Period} AND r.TableInstanceId = {instances[kit.T]} AND r.RowKey = x.RowKey;
            SELECT @methodology;
            """))[0][0]!;
}
