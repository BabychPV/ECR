// tests/Ecr.Infrastructure.Tests/Reporting/RptArchivedPermitCellTests.cs
using System.Globalization;
using System.Xml.Linq;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// The archived part of <c>rpt.v_DocumentCellsByPermit</c>: whose number is it, if the permit stands in another month of the archived year. As for the live
/// months (<see cref="RptPermitCellCostTests"/>), it is looked for by the keys of the row.
/// </summary>
/// <remarks>
/// Mutation: <c>05-rpt-views.sql | ORDER BY bi.PeriodKey DESC) AS byr | ORDER BY bi.PeriodKey) AS byr</c> (both places) gives the permit of the first month.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait("Requirement", "F208")]
public sealed class RptArchivedPermitCellTests(RptArchivedPermitCellWorld world, ITestOutputHelper output) : IClassFixture<RptArchivedPermitCellWorld>
{
    /// <summary>The numbers of March of one row each, or of the months of the header; every number is shown once, with its permit.</summary>
    /// <param name="rowKey">Row.</param>
    /// <param name="expected">Copy of the sheet, month, permit and number.</param>
    [Theory]
    [InlineData("CHANGED", "1 202603 B 1; 2 202603 D 2")] // January and February differ: the last month has it, each copy its own.
    [InlineData("OWN", "1 202603 C 3")]                   // The row has a permit itself: no other month is asked.
    [InlineData("DELETED", "1 202603 A 4")]               // The row of the last month is deleted.
    [InlineData("ROW_TWICE", "1 202603 B 5")]             // February is in the archive twice.
    [InlineData("CELL_TWICE", "1 202603 C 6")]            // The permit cell of the row is.
    [InlineData("HEADER", "1 202601 A 7; 1 202602 B 8")]  // A table without a permit column: the header, another permit from February on.
    public async Task A_number_of_an_archived_year_belongs_to_one_permit(string rowKey, string expected)
        => Assert.Equal(expected, await world.ShownAsync("KINDS", rowKey));

    /// <summary>
    /// January was approved without the number that is kept once for the year, so February shows it, with the permit of January, the month that owns
    /// the permit of a year. What later months have stored (February A, June B) is on no page and gives the number no permit (F229).
    /// </summary>
    [Theory]
    [InlineData("CHANGED", "1 202602  9")]  // January has no permit: none is shown.
    [InlineData("KEPT", "1 202602 A 10")]   // January A, June B.
    public async Task A_number_of_the_year_shown_in_a_later_month_belongs_to_the_permit_of_the_month_that_owns_it(string rowKey, string expected)
        => Assert.Equal(expected, await world.ShownAsync("LATE", rowKey));

    /// <summary>
    /// The price: how many rows of the archive the steps of the plan take in their hands, for a hundred rows of January whose permit stands in June, and for a
    /// thousand. At worst each shown row goes through its table in each month of the year. Going through the rows of all documents for each of them is
    /// what this stands guard against.
    /// </summary>
    /// <remarks>
    /// Rows and not pages: the pages of a columnstore are not told by step. Measured on 2025: 19,012 rows for a thousand
    /// shown; made to go through all documents for each row it takes 7.8 million for a hundred.
    /// </remarks>
    [Theory]
    [InlineData("HUNDRED", 100, true)]
    [InlineData("HUNDRED", 100, false)]
    [InlineData("THOUSAND", 1000, true)]
    [InlineData("THOUSAND", 1000, false)]
    public async Task The_permit_of_an_archived_number_does_not_cost_the_rows_of_all_documents(string document, int rows, bool expectsFewRows)
    {
        await world.ExpectAsync(expectsFewRows);

        var (shown, taken) = await world.RowsTakenAsync(document);

        var limit = (2L * rows * RptArchivedPermitCellWorld.Months * rows) + (2 * await world.RowsKeptAsync());
        output.WriteLine($"{document}: {taken} rows of the archive for {shown} shown, the limit is {limit}");
        Assert.Equal(rows, shown);
        Assert.True(taken > 0 && taken <= limit, $"{document}: {taken} rows of the archive for {shown} shown; the limit is {limit}");
    }

    /// <summary>
    /// F249, E09: a shown row asks its own months for the permit, from December back to the one that has it (June: seven), whatever else the archive holds and
    /// whatever joins the server prefers. Worked out for the whole archive, each report of a list of documents read all of it again for every shown row.
    /// </summary>
    /// <param name="document">Document; none: the month of a hundred other documents.</param>
    /// <param name="list">The document is asked for in a list, so the server expects one row.</param>
    /// <param name="hint">A further hint for the query.</param>
    /// <param name="rows">Shown rows.</param>
    [Theory]
    [Trait("Requirement", "F249")]
    [InlineData("HUNDRED", false, null, 100)]
    [InlineData("THOUSAND", false, null, 1000)]
    [InlineData("HUNDRED", true, null, 100)]
    [InlineData("THOUSAND", true, null, 1000)]
    [InlineData("HUNDRED", true, "USE HINT ('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_150')", 100)] // SQL Server 2019 decides the order for itself.
    [InlineData("THOUSAND", true, "USE HINT ('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_150')", 1000)]
    [InlineData(null, false, null, 2000)]
    [InlineData(null, false, "LOOP JOIN", 2000)]
    public async Task A_shown_row_of_an_archived_year_reads_its_own_months_and_no_others(string? document, bool list, string? hint, int rows)
    {
        await world.ExpectAsync(fewRows: false);

        var (shown, taken) = await world.RowsTakenAsync(document, hint, "[br]", list);

        output.WriteLine($"{taken} rows of the archive for {shown} shown");
        Assert.Equal(rows, shown);
        Assert.InRange(taken, rows, rows * 7L);
    }

    /// <summary>
    /// F308: the parts of an archived number are read where they lie, in the archive or, of a month that is no period, in the live table. Beside the view that
    /// knew the archive only, a report of divided cells reads the same rows of the archive, and up to twice as many while copies are in both places (the look
    /// whether the archive has them too). Of the live table a cell takes its own parts, a few times: a pass over the parts of all documents is over the limit.
    /// </summary>
    /// <remarks>
    /// Measured on SQL Server 2025, rows of parts now and before: "arc" 1.0, "both" 1.4; "doc" 8 rows for a cell. The smallest case is timed five times, its
    /// single times are too short to compare.
    /// </remarks>
    /// <param name="place">Where the parts lie.</param>
    /// <param name="document">Document; none: the month of a hundred other documents.</param>
    /// <param name="cells">Divided cells, each in two.</param>
    [Theory]
    [Trait("Finding", "F308")]
    [InlineData("arc", "HUNDRED", 100)]
    [InlineData("arc", "THOUSAND", 1000)]
    [InlineData("arc", null, 2000)]
    [InlineData("doc", "HUNDRED", 100)]
    [InlineData("doc", "THOUSAND", 1000)]
    [InlineData("doc", null, 2000)]
    [InlineData("both", "THOUSAND", 1000)]
    public async Task The_parts_of_an_archived_number_cost_no_more_than_a_few_times_the_archive_alone(string place, string? document, int cells)
    {
        var times = document == "HUNDRED" ? 5 : 1;
        await world.DivideAsync();
        try
        {
            await world.ExpectAsync(fewRows: false);
            var (formerRows, former, formerTime) = await world.PartsTakenAsync("rpt.v_FormerNumbersByPermit", document, times);
            await world.PutPartsAsync(place);

            var (rows, taken, time) = await world.PartsTakenAsync("rpt.v_DocumentNumbersByPermit", document, times);

            output.WriteLine($"{place} {document ?? "OTHER"}: {taken} rows of parts for {rows} shown, {string.Join('/', time)} ms; the archive alone {former}, {string.Join('/', formerTime)} ms");
            Assert.Equal((2 * cells, 2 * cells), (formerRows, rows));
            Assert.InRange(taken, 2 * cells, place switch { "arc" => former * 5 / 4, "doc" => 10L * cells, _ => 2 * former });
        }
        finally
        {
            await world.JoinAsync();
        }
    }

    /// <summary>
    /// The same for the results of methodologies: the month of the result first, then the other months. Worked out for the whole archive, a report of one
    /// document reserved memory for all of it (85 MB with 780,000 archived rows, now 7 MB) and did not finish in a minute.
    /// </summary>
    [Theory]
    [Trait("Requirement", "F171")]
    [InlineData("rpt.v_CalculationResult", "HUNDRED", 100, false)]
    [InlineData("rpt.v_CalculationResult", "THOUSAND", 1000, false)]
    [InlineData("rpt.v_CalculationResult", "THOUSAND", 1000, true)]
    [InlineData("rpt.v_CalculationResultByPermit", "THOUSAND", 1000, false)]
    [InlineData("rpt.v_CalculationResultByPermit", "THOUSAND", 1000, true)]
    public async Task A_result_of_an_archived_year_reads_its_own_months_and_no_others(string view, string document, int rows, bool expectsFewRows)
    {
        await world.ExpectAsync(expectsFewRows);

        var (shown, taken) = await world.RowsTakenAsync(document, alias: "[w]", view: view);

        output.WriteLine($"{taken} rows of the archive for {shown} results");
        Assert.Equal(rows, shown);
        Assert.InRange(taken, rows, rows * 8L);
    }

    /// <summary>
    /// F229: the archive changes no number and no permit. Tables of a layout by month and of a year layout, months in columns or one per period, the permit
    /// column with a month of its own or without; forty rows each, the permits differ from month to month, some are missing, some rows are deleted.
    /// </summary>
    /// <param name="view">View: every column is compared but the one that says where the month lies.</param>
    [Theory]
    [Trait("Requirement", "F229")]
    [InlineData("rpt.v_DocumentCellsByPermit")]
    [InlineData("rpt.v_DocumentNumbersByPermit")]
    [InlineData("rpt.v_CalculationResult")]
    [InlineData("rpt.v_CalculationResultByPermit")]
    public async Task An_archived_year_shows_the_numbers_and_permits_it_showed_before(string view)
    {
        var (live, permits, lost, added) = await world.ArchivedAsync(view);

        output.WriteLine($"{live} lines, {permits} with a permit");
        Assert.True(permits > 1000 && permits < live, $"{permits} of {live} lines have a permit: the comparison would show little.");
        Assert.Equal((0, 0), (lost, added));
    }
}

/// <summary>
/// An archived year of two projects: KINDS and LATE for the answers, HUNDRED and THOUSAND for the price, with the permit in June only. A hundred documents
/// stand beside them.
/// </summary>
public sealed class RptArchivedPermitCellWorld : IAsyncLifetime
{
    internal const int Months = 12;

    private SqlServerFixture? _database;

    /// <inheritdoc />
    public async Task InitializeAsync()
    {
        _database = SqlServerFixture.WithOwnDatabase("_arcpermit");
        await _database.InitializeAsync();
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = World;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }

    /// <inheritdoc />
    public Task DisposeAsync() => _database?.DisposeAsync() ?? Task.CompletedTask;

    /// <summary>What the view shows of one row: copy of the sheet, month, permit and number.</summary>
    internal async Task<string> ShownAsync(string document, string rowKey)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText =
            "SELECT SheetCopyOrdinal, PeriodKey, PermitEntryCode, ValueNumeric, IsArchived FROM rpt.v_DocumentCellsByPermit "
            + "WHERE DocumentKey = @document AND RowKey = @row ORDER BY ValueNumeric";
        command.Parameters.AddWithValue("@document", document);
        command.Parameters.AddWithValue("@row", rowKey);
        var shown = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            Assert.True(reader.GetBoolean(4), "The number was not read from the archive.");
            shown.Add(string.Create(CultureInfo.InvariantCulture, $"{reader[0]} {reader[1]} {reader[2]} {reader.GetDecimal(3):0}"));
        }

        return string.Join("; ", shown);
    }

    /// <summary>Fresh statistics, or tables that say they hold one row.</summary>
    internal async Task ExpectAsync(bool fewRows)
    {
        await using var connection = await OpenAsync();
        foreach (var table in new[] { "arc.TableInstance", "arc.TableRow", "arc.CellValue" })
        {
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 300;
            command.CommandText = fewRows
                ? $"UPDATE STATISTICS {table} WITH ROWCOUNT = 1, PAGECOUNT = 1;"
                : $"DBCC UPDATEUSAGE (0, N'{table}') WITH COUNT_ROWS, NO_INFOMSGS; UPDATE STATISTICS {table} WITH FULLSCAN;";
            await command.ExecuteNonQueryAsync();
        }
    }

    /// <summary>A view of tables of many kinds, live and then archived: lines, lines with a permit, lines only live, lines only archived. Nothing of it stays.</summary>
    internal async Task<(int Live, int Permits, int Lost, int Added)> ArchivedAsync(string view)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = $$"""
            SET NOCOUNT ON; SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            DECLARE @t datetime2 = '2026-01-10', @reg int = (SELECT Id FROM cfg.RegistryDef WHERE Code = N'ARCPERMIT'), @layout tinyint = 0, @p int, @v int, @s int, @mv int;
            SELECT No INTO #n FROM (SELECT TOP (100) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS No FROM sys.all_columns) AS x;
            CREATE TABLE #tab (TableDefId int NOT NULL, DocumentId bigint NOT NULL, Q int NOT NULL, Permit int NOT NULL, Kind int NOT NULL);
            INSERT INTO calc.Methodology (Code, NameL10n) VALUES (N'ARCSAME', N'{}');
            INSERT INTO calc.MethodologyVersion (MethodologyId, Version, Level, Status, CreatedAt, CreatedByUserId) VALUES (SCOPE_IDENTITY(), N'1', 0, 0, @t, 1);
            SET @mv = SCOPE_IDENTITY();
            WHILE @layout <= 1
            BEGIN
                DECLARE @name nvarchar(20) = CONCAT(N'ARCSAME', @layout), @doc bigint, @kind int = 0;
                INSERT INTO cfg.Template (Code, NameL10n, CreatedAt, CreatedByUserId) VALUES (@name, N'{}', @t, 1);
                INSERT INTO cfg.TemplateVersion (TemplateId, Version, Status, CreatedAt, CreatedByUserId, Layout) VALUES (SCOPE_IDENTITY(), N'1', 0, @t, 1, @layout);
                SET @v = SCOPE_IDENTITY();
                INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal) VALUES (@v, N'S', N'{}', 1);
                SET @s = SCOPE_IDENTITY();
                INSERT INTO doc.Project (Code, NameL10n, PeriodStart, PeriodEnd, TemplateVersionId, PeriodKind, PeriodPolicyId, TimeZoneId, Status)
                VALUES (@name, N'{}', '20260101', '20261231', @v, 0, (SELECT MIN(Id) FROM doc.PeriodPolicy), N'Asia/Atyrau', 1);
                SET @p = SCOPE_IDENTITY();
                INSERT INTO doc.Period (ProjectId, PeriodKey, Sequence, PeriodStart, PeriodEnd, State, ComputedOpenAt, ComputedGraceAt, ComputedCloseAt, StateChangedAt)
                SELECT @p, 202600 + No, No, DATEFROMPARTS(2026, No, 1), EOMONTH(DATEFROMPARTS(2026, No, 1)), 0, @t, @t, @t, @t FROM #n WHERE No <= {{Months}};
                INSERT INTO doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId) VALUES (@p, @name, @t, 1, @t, 1);
                SET @doc = SCOPE_IDENTITY();
                WHILE @kind < 6  -- the layouts 0, 1 and 3; the permit column with March as its month, or without a month
                BEGIN
                    DECLARE @td int, @q int, @c int;
                    INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode)
                    VALUES (@s, CONCAT(N'T', @kind), N'{}', @kind + 1, CHOOSE(@kind / 2 + 1, 0, 1, 3), 0);
                    SET @td = SCOPE_IDENTITY();
                    INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType) VALUES (@td, N'Q', N'{}', 1, {{(int)CellDataType.Decimal}});
                    SET @q = SCOPE_IDENTITY();
                    INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType, IsMonthColumn, MonthNumber)
                    SELECT @td, CONCAT(N'M', No), N'{}', 1 + No, {{(int)CellDataType.Decimal}}, 1, No FROM #n WHERE No <= {{Months}} AND @kind / 2 <> 1;
                    INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType, LookupRegistryDefId, IsMonthColumn, MonthNumber)
                    VALUES (@td, N'PERMIT', N'{}', 20, {{(int)CellDataType.Lookup}}, @reg, @kind % 2, CASE @kind % 2 WHEN 1 THEN 3 END);
                    SET @c = SCOPE_IDENTITY();
                    INSERT INTO #tab (TableDefId, DocumentId, Q, Permit, Kind) VALUES (@td, @doc, @q, @c, @kind);
                    SET @kind += 1;
                END;
                UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = @t, PublishedByUserId = 1 WHERE Id = @v;
                SET @layout += 1;
            END;

            SELECT NEXT VALUE FOR doc.TableInstanceSeq AS Id, 202600 + m.No AS PeriodKey, m.No AS Mo, t.* INTO #i FROM #tab AS t JOIN #n AS m ON m.No <= {{Months}};
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt) SELECT PeriodKey, Id, DocumentId, TableDefId, @t, @t FROM #i;
            SELECT NEXT VALUE FOR doc.TableRowSeq AS Id, i.Id AS InstanceId, i.PeriodKey, i.Mo, i.DocumentId, i.TableDefId, i.Q, i.Permit, n.No,
                   (n.No * 7 + i.Mo * 5 + i.Kind + n.No / i.Mo) % 9 AS Pick INTO #r
              FROM #i AS i JOIN #n AS n ON n.No <= 40 AND (n.No + i.Mo) % 11 <> 0;  -- a row is missing in some months
            INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, IsDeleted, ModifiedAt)
            SELECT PeriodKey, Id, InstanceId, CONCAT(N'R', No), No, CASE WHEN (No + Mo) % 13 = 0 THEN 1 ELSE 0 END, @t FROM #r;
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric)
            SELECT PeriodKey, Id, Q, TableDefId, No * 100 + Mo FROM #r
            UNION ALL
            SELECT r.PeriodKey, r.Id, c.Id, r.TableDefId, r.No * 100 + r.Mo + 0.5 FROM #r AS r JOIN cfg.ColumnDef AS c ON c.TableDefId = r.TableDefId AND c.MonthNumber = r.Mo AND c.Id <> r.Permit;
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueRegistryEntryId)
            SELECT r.PeriodKey, r.Id, r.Permit, r.TableDefId, e.Id FROM #r AS r  -- A to D, or none; every fifth row has none in the whole year
              JOIN dic.RegistryEntry AS e ON e.RegistryDefId = @reg AND e.Code = CHOOSE(r.Pick + 1, N'A', N'B', N'C', N'D') WHERE r.No % 5 <> 0;
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            SELECT d.ProjectId, 202600 + n.No, d.Id, N'Current', @t, @t FROM doc.Document AS d JOIN #n AS n ON n.No <= {{Months}} WHERE d.BusinessKey LIKE N'ARCSAME_';
            INSERT INTO calc.CalculationResult (Id, PeriodKey, CalculationRunId, MethodologyVersionId, DocumentId, TableInstanceId, SourceRowKey, OutputCode, Value, UnitId)
            SELECT NEXT VALUE FOR calc.CalculationResultSeq, r.PeriodKey, u.Id, @mv, r.DocumentId, r.InstanceId, CONCAT(N'R', r.No), N'OUT', r.No, (SELECT MIN(Id) FROM uom.Unit)
              FROM #r AS r JOIN calc.CalculationRun AS u ON u.DocumentId = r.DocumentId AND u.PeriodKey = r.PeriodKey;

            UPDATE STATISTICS doc.TableInstance; UPDATE STATISTICS doc.TableRow; UPDATE STATISTICS doc.CellValue; UPDATE STATISTICS calc.CalculationResult;
            SELECT * INTO #live FROM {{view}} WHERE DocumentId IN (SELECT DocumentId FROM #tab);
            INSERT INTO arc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt FROM doc.TableInstance WHERE Id IN (SELECT Id FROM #i);
            INSERT INTO arc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, IsDeleted, ModifiedAt)
            SELECT PeriodKey, Id, TableInstanceId, RowKey, Ordinal, IsDeleted, ModifiedAt FROM doc.TableRow WHERE Id IN (SELECT Id FROM #r);
            INSERT INTO arc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueRegistryEntryId, IsCalculated, IsEmpty)
            SELECT PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueRegistryEntryId, IsCalculated, IsEmpty FROM doc.CellValue WHERE TableRowId IN (SELECT Id FROM #r);
            DELETE doc.CellValue WHERE TableRowId IN (SELECT Id FROM #r);
            DELETE doc.TableRow WHERE Id IN (SELECT Id FROM #r);
            DELETE doc.TableInstance WHERE Id IN (SELECT Id FROM #i);
            UPDATE STATISTICS arc.TableInstance; UPDATE STATISTICS arc.TableRow; UPDATE STATISTICS arc.CellValue;
            SELECT * INTO #archived FROM {{view}} WHERE DocumentId IN (SELECT DocumentId FROM #tab);
            IF EXISTS (SELECT 1 FROM #archived WHERE IsArchived = 0) OR EXISTS (SELECT 1 FROM #live WHERE IsArchived = 1) THROW 50000, N'A line was read from the wrong place.', 1;
            ALTER TABLE #live DROP COLUMN IsArchived;
            ALTER TABLE #archived DROP COLUMN IsArchived;
            SELECT (SELECT COUNT(*) FROM #live), (SELECT COUNT(*) FROM #live WHERE PermitId IS NOT NULL),
                   (SELECT COUNT(*) FROM (SELECT * FROM #live EXCEPT SELECT * FROM #archived) AS x), (SELECT COUNT(*) FROM (SELECT * FROM #archived EXCEPT SELECT * FROM #live) AS x)
                 + ABS((SELECT COUNT(*) FROM #live) - (SELECT COUNT(*) FROM #archived));  -- EXCEPT does not see a line twice
            ROLLBACK;
            """;
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var answer = (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3));
        while (await reader.NextResultAsync())
        {
            // to the end: an error of the ROLLBACK must not be lost
        }

        return answer;
    }

    /// <summary>
    /// The numbers of January of HUNDRED, THOUSAND and the hundred others divided in two from the 10th, the parts in the archive; and the view as it was when it
    /// read the archive only.
    /// </summary>
    internal async Task DivideAsync()
    {
        await JoinAsync();
        await ExecuteAsync("""
            SELECT DISTINCT i.DocumentId, i.TableDefId, r.RowKey, q.Id AS Q, k.Id AS Permit, c.ValueNumeric
              INTO #cells
              FROM arc.TableInstance AS i
              JOIN doc.Document AS d ON d.Id = i.DocumentId AND (d.BusinessKey IN (N'HUNDRED', N'THOUSAND') OR d.BusinessKey LIKE N'OTHER%')
              JOIN arc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
              JOIN cfg.ColumnDef AS q ON q.TableDefId = i.TableDefId AND q.Code = N'Q'
              JOIN cfg.ColumnDef AS k ON k.TableDefId = i.TableDefId AND k.Code = N'PERMIT'
              JOIN arc.CellValue AS c ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id AND c.ColumnDefId = q.Id
             WHERE i.PeriodKey = 202601;
            INSERT INTO doc.PermitSegment (DocumentId, TableDefId, ColumnDefId, RowKey, ValidFrom, RegistryEntryId, CreatedAt, CreatedByUserId)
            SELECT DocumentId, TableDefId, Permit, RowKey, '20260110', (SELECT MAX(Id) FROM dic.RegistryEntry), '20260110',
                   (SELECT Id FROM sec.[User] WHERE UserName = N'arcpermit')
              FROM #cells;
            INSERT INTO arc.CellPermitPart WITH (TABLOCK) (PeriodKey, Id, DocumentId, TableDefId, RowKey, ColumnDefId, PartNo, RegistryEntryId, DayFrom, DayTo, ValueNumeric)
            SELECT 202601, ROW_NUMBER() OVER (ORDER BY c.DocumentId, c.RowKey, x.PartNo), c.DocumentId, c.TableDefId, c.RowKey, c.Q, x.PartNo,
                   (SELECT MAX(Id) FROM dic.RegistryEntry), x.DayFrom, x.DayTo, c.ValueNumeric / 2
              FROM #cells AS c CROSS JOIN (VALUES (1, '20260101', '20260109'), (2, '20260110', '20260131')) AS x (PartNo, DayFrom, DayTo);
            DECLARE @view nvarchar(max) = REPLACE(REPLACE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.v_DocumentNumbersByPermit')),
                N'rpt.v_DocumentNumbersByPermit', N'rpt.v_FormerNumbersByPermit'), N'rpt.fn_ArchivedParts()', N'arc.CellPermitPart');
            EXEC (@view);
            """);
    }

    /// <summary>The parts in the archive, in the live table, or in both under other ids, as while a year is given back.</summary>
    internal async Task PutPartsAsync(string place)
    {
        if (place != "arc")
        {
            await ExecuteAsync("""
                INSERT INTO doc.CellPermitPart (PeriodKey, DocumentId, TableDefId, SheetCopyId, RowKey, ColumnDefId, PartNo, RegistryEntryId, DayFrom, DayTo, ValueNumeric)
                SELECT PeriodKey, DocumentId, TableDefId, SheetCopyId, RowKey, ColumnDefId, PartNo, RegistryEntryId, DayFrom, DayTo, ValueNumeric FROM arc.CellPermitPart;
                UPDATE STATISTICS doc.CellPermitPart WITH FULLSCAN;
                """);
        }

        if (place == "doc")
        {
            await ExecuteAsync("TRUNCATE TABLE arc.CellPermitPart;");
        }
    }

    /// <summary>Nothing is divided, as the world was made.</summary>
    internal Task JoinAsync()
        => ExecuteAsync("""
            DROP VIEW IF EXISTS rpt.v_FormerNumbersByPermit;
            DELETE FROM doc.PermitSegment WHERE TableDefId IS NOT NULL;
            TRUNCATE TABLE arc.CellPermitPart;
            DELETE FROM doc.CellPermitPart;
            """);

    /// <summary>The rows shown and taken by one run, and the times of all of them in order of size.</summary>
    internal async Task<(int Shown, long Taken, IReadOnlyList<long> Milliseconds)> PartsTakenAsync(string view, string? document, int times)
    {
        var runs = new List<(int Shown, long Taken, long Milliseconds)>();
        for (var i = 0; i < times; i++)
        {
            runs.Add(await PartsTakenAsync(view, document));
        }

        return (runs[^1].Shown, runs[^1].Taken, [.. runs.Select(r => r.Milliseconds).Order()]);
    }

    /// <summary>One report of January of divided numbers: the shown rows, the rows of parts that the steps of its plan take, and its time with the plan made.</summary>
    private async Task<(int Shown, long Taken, long Milliseconds)> PartsTakenAsync(string view, string? document)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = $"SET STATISTICS XML ON; SELECT * FROM {view} WHERE "
                              + (document is null ? "DocumentKey LIKE N'OTHER%'" : "DocumentKey = @document") + " AND PeriodKey = 202601 AND IsPart = 1 OPTION (RECOMPILE);";
        command.Parameters.AddWithValue("@document", (object?)document ?? DBNull.Value);
        var (shown, taken, time) = (0, 0L, 0L);
        await using var reader = await command.ExecuteReaderAsync();
        do
        {
            while (await reader.ReadAsync())
            {
                if (reader.FieldCount > 1)
                {
                    shown++;
                }
                else if (reader.GetValue(0) is string text && text.StartsWith("<ShowPlanXML", StringComparison.Ordinal))
                {
                    var plan = XDocument.Parse(text);
                    time = plan.Descendants().Where(e => e.Name.LocalName == "QueryTimeStats").Sum(e => (long?)e.Attribute("ElapsedTime") ?? 0);
                    taken += plan.Descendants().Where(e => e.Name.LocalName == "RelOp"
                            && (string?)e.Elements().SelectMany(x => x.Elements()).FirstOrDefault(x => x.Name.LocalName == "Object")?.Attribute("Table") == "[CellPermitPart]")
                        .SelectMany(e => e.Elements().Where(x => x.Name.LocalName == "RunTimeInformation").Elements())
                        .Sum(t => Math.Max((long?)t.Attribute("ActualRowsRead") ?? 0, (long?)t.Attribute("ActualRows") ?? 0));
                }
            }
        }
        while (await reader.NextResultAsync());

        return (shown, taken, time);
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>All rows of the three tables.</summary>
    internal async Task<long> RowsKeptAsync()
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT (SELECT COUNT_BIG(*) FROM arc.TableInstance) + (SELECT COUNT_BIG(*) FROM arc.TableRow) + (SELECT COUNT_BIG(*) FROM arc.CellValue)";
        return (long)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>One report of January: the shown rows, and the rows that the steps of its plan read of the three tables.</summary>
    /// <param name="document">Document; none: the hundred documents that stand beside.</param>
    /// <param name="hint">A further hint for the query.</param>
    /// <param name="alias">Only the steps that read a table under this name.</param>
    /// <param name="list">The document is asked for in a list.</param>
    /// <param name="view">View.</param>
    internal async Task<(int Shown, long Taken)> RowsTakenAsync(string? document, string? hint = null, string? alias = null, bool list = false, string view = "rpt.v_DocumentCellsByPermit")
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText =
            $"SET STATISTICS XML ON; SELECT * FROM {view} WHERE "
            + (document is null ? "DocumentKey LIKE N'OTHER%'" : list ? "DocumentId IN (SELECT Id FROM doc.Document WHERE BusinessKey = @document)" : "DocumentKey = @document") + " AND PeriodKey = 202601 "
            + (hint is null ? "OPTION (RECOMPILE);" : $"OPTION (RECOMPILE, {hint});");
        command.Parameters.AddWithValue("@document", (object?)document ?? DBNull.Value);
        var (shown, taken) = (0, 0L);
        await using var reader = await command.ExecuteReaderAsync();
        do
        {
            while (await reader.ReadAsync())
            {
                if (reader.FieldCount > 1)
                {
                    shown++;
                }
                else if (reader.GetValue(0) is string text && text.StartsWith("<ShowPlanXML", StringComparison.Ordinal))
                {
                    taken += XDocument.Parse(text).Descendants().Where(e => e.Name.LocalName == "RelOp").Sum(e => RowsOfStep(e, alias));
                }
            }
        }
        while (await reader.NextResultAsync());

        return (shown, taken);
    }

    /// <summary>The archive holds the same twenty times more: other documents of the year, and other years. The database is that of one class, and is dropped with it.</summary>
    internal async Task GrowAsync()
    {
        await using var connection = await OpenAsync();
        for (var i = 1; i <= 20; i++)
        {
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 300;
            var (ids, period, document) = (i * 100_000_000L, i % 2 == 0 ? 50 * i : 0, i % 2 == 0 ? 0 : i * 1_000_000L);
            command.CommandText = $"""
                INSERT INTO arc.TableInstance WITH (TABLOCK) (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
                SELECT PeriodKey - {period}, Id + {ids}, DocumentId + {document}, TableDefId, CreatedAt, ModifiedAt, SheetCopyId FROM arc.TableInstance WHERE Id < 100000000;
                INSERT INTO arc.TableRow WITH (TABLOCK) (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, IsDeleted, ModifiedAt)
                SELECT PeriodKey - {period}, Id + {ids}, TableInstanceId + {ids}, RowKey, Ordinal, IsDeleted, ModifiedAt FROM arc.TableRow WHERE Id < 100000000;
                INSERT INTO arc.CellValue WITH (TABLOCK) (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueRegistryEntryId, IsCalculated, IsEmpty)
                SELECT PeriodKey - {period}, TableRowId + {ids}, ColumnDefId, TableDefId, ValueNumeric, ValueRegistryEntryId, IsCalculated, IsEmpty FROM arc.CellValue WHERE TableRowId < 100000000;
                """;
            await command.ExecuteNonQueryAsync();
        }

        await ExpectAsync(fewRows: false);
    }

    /// <summary>The first run of a report of January: rows, and the memory its plan asks for, is given and uses, in KB.</summary>
    internal async Task<(int Shown, long Wanted, long Granted, long Used)> MemoryAsync(string view, string document, int level)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = $"SET STATISTICS XML ON; SELECT * FROM {view} WHERE DocumentKey = @document AND PeriodKey = 202601 "
                              + $"OPTION (RECOMPILE, USE HINT ('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_{level}'));";
        command.Parameters.AddWithValue("@document", document);
        var (shown, memory) = (0, (XElement?)null);
        await using var reader = await command.ExecuteReaderAsync();
        do
        {
            while (await reader.ReadAsync())
            {
                if (reader.FieldCount > 1)
                {
                    shown++;
                }
                else if (reader.GetValue(0) is string text && text.StartsWith("<ShowPlanXML", StringComparison.Ordinal))
                {
                    memory = XDocument.Parse(text).Descendants().Single(e => e.Name.LocalName == "MemoryGrantInfo");
                }
            }
        }
        while (await reader.NextResultAsync());

        long Of(string name) => (long?)memory!.Attribute(name) ?? 0;
        return (shown, Of("SerialDesiredMemory"), Of("GrantedMemory"), Of("MaxUsedMemory"));
    }

    /// <summary>Edition and version of the server.</summary>
    internal async Task<string> ServerAsync()
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CONCAT(CAST(SERVERPROPERTY('Edition') AS nvarchar(100)), N' ', CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(50)))";
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static long RowsOfStep(XElement step, string? alias)
    {
        var source = step.Elements().SelectMany(e => e.Elements()).FirstOrDefault(e => e.Name.LocalName == "Object");
        return (string?)source?.Attribute("Schema") == "[arc]" && (string?)source!.Attribute("Table") is ("[TableInstance]" or "[TableRow]" or "[CellValue]")
            && (alias is null || (string?)source.Attribute("Alias") == alias)
            ? step.Elements().Where(e => e.Name.LocalName == "RunTimeInformation").Elements()
                .Sum(t => Math.Max((long?)t.Attribute("ActualRowsRead") ?? 0, (long?)t.Attribute("ActualRows") ?? 0))
            : 0;
    }

    private async Task<SqlConnection> OpenAsync()
    {
        var connection = new SqlConnection(_database!.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static readonly string World = $$"""
        SET NOCOUNT ON; SET XACT_ABORT ON;
        DECLARE @t datetime2 = '2026-01-10', @reg int, @p int, @q int, @c int, @a int, @b int, @bq int, @field int, @sheet int, @copy bigint, @user int;
        INSERT INTO sec.[User] (UserName, DisplayName, Provider, PasswordHash, SecurityStamp, CreatedAt) VALUES (N'arcpermit', N'arcpermit', 1, N'not-a-real-hash', N'-', @t);
        SET @user = SCOPE_IDENTITY();
        IF NOT EXISTS (SELECT 1 FROM doc.PeriodPolicy) INSERT INTO doc.PeriodPolicy (Code) VALUES (N'ARCPERMIT');
        SELECT TOP (1000) IDENTITY(int, 1, 1) AS No INTO #n FROM sys.all_columns;
        INSERT INTO cfg.RegistryDef (Code, NameL10n) VALUES (N'ARCPERMIT', N'{}');
        SET @reg = SCOPE_IDENTITY();
        INSERT INTO cfg.PermitTypeDef (Code, NameL10n, Category, HeaderRegistryDefId, Status, PublishedAt, PublishedByUserId)
        VALUES (N'ARCPERMIT', N'{}', 1, @reg, 1, @t, 1);
        INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, CreatedAt, CreatedByUserId)
        SELECT @reg, x.Code, N'{}', @t, 1 FROM (VALUES (N'D'), (N'C'), (N'B'), (N'A')) AS x (Code);

        -- Two templates: every month on its own page, and the year on one page.
        DECLARE @def TABLE (Layout tinyint NOT NULL, ProjectId int NOT NULL, SheetId int NOT NULL, TableA int NOT NULL, Q int NOT NULL, Permit int NOT NULL);
        DECLARE @layout tinyint = 0;
        WHILE @layout <= 1
        BEGIN
            DECLARE @name nvarchar(20) = CONCAT(N'ARCPERMIT', @layout), @v int;
            INSERT INTO cfg.Template (Code, NameL10n, CreatedAt, CreatedByUserId) VALUES (@name, N'{}', @t, 1);
            INSERT INTO cfg.TemplateVersion (TemplateId, Version, Status, CreatedAt, CreatedByUserId, Layout) VALUES (SCOPE_IDENTITY(), N'1', 0, @t, 1, @layout);
            SET @v = SCOPE_IDENTITY();
            INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal) VALUES (@v, N'S', N'{}', 1);
            SET @sheet = SCOPE_IDENTITY();
            INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode) VALUES (@sheet, N'A', N'{}', 1, 0, 0);
            SET @a = SCOPE_IDENTITY();
            INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType) VALUES (@a, N'Q', N'{}', 1, {{(int)CellDataType.Decimal}});
            SET @q = SCOPE_IDENTITY();
            INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType, LookupRegistryDefId)
            VALUES (@a, N'PERMIT', N'{}', 2, {{(int)CellDataType.Lookup}}, @reg);
            SET @c = SCOPE_IDENTITY();
            IF @layout = 0
            BEGIN
                INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode) VALUES (@sheet, N'B', N'{}', 2, 0, 0);
                SET @b = SCOPE_IDENTITY();
                INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType) VALUES (@b, N'Q', N'{}', 1, {{(int)CellDataType.Decimal}});
                SET @bq = SCOPE_IDENTITY();
                INSERT INTO cfg.HeaderFieldDef (TemplateVersionId, Code, LabelL10n, Ordinal, DataType, LookupRegistryDefId)
                VALUES (@v, N'PERMIT_H', N'{}', 1, {{(int)CellDataType.Lookup}}, @reg);
                SET @field = SCOPE_IDENTITY();
            END;
            UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = @t, PublishedByUserId = 1 WHERE Id = @v;
            INSERT INTO doc.Project (Code, NameL10n, PeriodStart, PeriodEnd, TemplateVersionId, PeriodKind, PeriodPolicyId, TimeZoneId, Status)
            VALUES (@name, N'{}', '20260101', '20261231', @v, 0, (SELECT MIN(Id) FROM doc.PeriodPolicy), N'Asia/Atyrau', 1);
            SET @p = SCOPE_IDENTITY();
            INSERT INTO doc.Period (ProjectId, PeriodKey, Sequence, PeriodStart, PeriodEnd, State, ComputedOpenAt, ComputedGraceAt, ComputedCloseAt, StateChangedAt)
            SELECT @p, 202600 + No, No, DATEFROMPARTS(2026, No, 1), EOMONTH(DATEFROMPARTS(2026, No, 1)), 0, @t, @t, @t, @t FROM #n WHERE No <= {{Months}};
            INSERT INTO @def (Layout, ProjectId, SheetId, TableA, Q, Permit) VALUES (@layout, @p, @sheet, @a, @q, @c);
            SET @layout += 1;
        END;
        INSERT INTO doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId)
        SELECT d.ProjectId, x.DocKey, @t, 1, @t, 1
          FROM (VALUES (0, N'KINDS'), (0, N'BESIDE'), (0, N'HUNDRED'), (0, N'THOUSAND'), (1, N'LATE')) AS x (Layout, DocKey) JOIN @def AS d ON d.Layout = x.Layout;
        INSERT INTO doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId)
        SELECT d.ProjectId, CONCAT(N'OTHER', n.No), @t, 1, @t, 1 FROM #n AS n JOIN @def AS d ON d.Layout = 0 WHERE n.No <= 100;

        INSERT INTO doc.DocumentSheet (DocumentId, SheetDefId) SELECT x.Id, d.SheetId FROM doc.Document AS x JOIN @def AS d ON d.Layout = 0 WHERE x.BusinessKey = N'KINDS';
        INSERT INTO doc.DocumentSheet (DocumentId, SheetDefId, CopyOfId, CopyOrdinal) SELECT DocumentId, SheetDefId, Id, 2 FROM doc.DocumentSheet WHERE Id = SCOPE_IDENTITY();
        SET @copy = SCOPE_IDENTITY();

        -- The rows of the archived year: the permit in the row, the number, and how often each is stored.
        CREATE TABLE #r (No int IDENTITY(1, 1) NOT NULL, DocKey nvarchar(20) COLLATE DATABASE_DEFAULT NOT NULL, TableCode nchar(1) COLLATE DATABASE_DEFAULT NOT NULL, IsCopy bit NOT NULL, PeriodKey int NOT NULL,
                         RowKey nvarchar(100) COLLATE DATABASE_DEFAULT NOT NULL, Permit nvarchar(10) COLLATE DATABASE_DEFAULT NULL, Q int NULL, IsDeleted bit NOT NULL DEFAULT 0, Permits int NOT NULL DEFAULT 1);
        INSERT INTO #r (DocKey, TableCode, IsCopy, PeriodKey, RowKey, Permit, Q, IsDeleted, Permits) VALUES
            (N'KINDS', 'A', 0, 202601, N'CHANGED', N'A', NULL, 0, 1), (N'KINDS', 'A', 0, 202602, N'CHANGED', N'B', NULL, 0, 1), (N'KINDS', 'A', 0, 202603, N'CHANGED', NULL, 1, 0, 1),
            (N'KINDS', 'A', 0, 202701, N'CHANGED', N'C', NULL, 0, 1), (N'BESIDE', 'A', 0, 202604, N'CHANGED', N'C', NULL, 0, 1),
            (N'KINDS', 'A', 1, 202601, N'CHANGED', N'C', NULL, 0, 1), (N'KINDS', 'A', 1, 202602, N'CHANGED', N'D', NULL, 0, 1), (N'KINDS', 'A', 1, 202603, N'CHANGED', NULL, 2, 0, 1),
            (N'KINDS', 'A', 0, 202601, N'OWN', N'A', NULL, 0, 1), (N'KINDS', 'A', 0, 202602, N'OWN', N'B', NULL, 0, 1), (N'KINDS', 'A', 0, 202603, N'OWN', N'C', 3, 0, 1),
            (N'KINDS', 'A', 0, 202601, N'DELETED', N'A', NULL, 0, 1), (N'KINDS', 'A', 0, 202602, N'DELETED', N'B', NULL, 1, 1), (N'KINDS', 'A', 0, 202603, N'DELETED', NULL, 4, 0, 1),
            (N'KINDS', 'A', 0, 202601, N'ROW_TWICE', N'A', NULL, 0, 1), (N'KINDS', 'A', 0, 202602, N'ROW_TWICE', N'B', NULL, 0, 1), (N'KINDS', 'A', 0, 202602, N'ROW_TWICE', N'B', NULL, 0, 1),
            (N'KINDS', 'A', 0, 202603, N'ROW_TWICE', NULL, 5, 0, 1), (N'KINDS', 'A', 0, 202603, N'CELL_TWICE', N'C', 6, 0, 2),
            (N'KINDS', 'B', 0, 202601, N'HEADER', NULL, 7, 0, 1), (N'KINDS', 'B', 0, 202602, N'HEADER', NULL, 8, 0, 1),
            (N'LATE', 'A', 0, 202601, N'CHANGED', NULL, 9, 0, 1), (N'LATE', 'A', 0, 202602, N'CHANGED', N'A', NULL, 0, 1), (N'LATE', 'A', 0, 202606, N'CHANGED', N'B', NULL, 0, 1),
            (N'LATE', 'A', 0, 202601, N'KEPT', N'A', 10, 0, 1), (N'LATE', 'A', 0, 202606, N'KEPT', N'B', NULL, 0, 1);
        -- The permit stands in June only, so each row of January is looked for in the year.
        INSERT INTO #r (DocKey, TableCode, IsCopy, PeriodKey, RowKey, Permit, Q)
        SELECT k.DocKey, 'A', 0, 202600 + m.No, CONCAT(N'R', n.No), CASE m.No WHEN 6 THEN N'A' END, n.No
          FROM (SELECT N'HUNDRED', 100 UNION ALL SELECT N'THOUSAND', 1000 UNION ALL SELECT CONCAT(N'OTHER', No), 20 FROM #n WHERE No <= 100) AS k (DocKey, Rows)
          JOIN #n AS n ON n.No <= k.Rows JOIN #n AS m ON m.No <= {{Months}};

        SELECT NEXT VALUE FOR doc.TableInstanceSeq AS Id, x.* INTO #i
          FROM (SELECT DISTINCT r.DocKey, r.TableCode, r.IsCopy, r.PeriodKey, d.Id AS DocumentId, t.Permit,
                       CASE r.TableCode WHEN 'A' THEN t.TableA ELSE @b END AS TableDefId, CASE r.TableCode WHEN 'A' THEN t.Q ELSE @bq END AS Q
                  FROM #r AS r JOIN doc.Document AS d ON d.BusinessKey = r.DocKey JOIN @def AS t ON t.ProjectId = d.ProjectId) AS x;
        INSERT INTO arc.TableInstance WITH (TABLOCK) (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
        SELECT PeriodKey, Id, DocumentId, TableDefId, @t, @t, CASE IsCopy WHEN 1 THEN @copy END FROM #i;
        SELECT NEXT VALUE FOR doc.TableRowSeq AS Id, i.Id AS TableInstanceId, i.TableDefId, i.Q AS QColumn, i.Permit AS PermitColumn, r.* INTO #rows
          FROM #r AS r JOIN #i AS i ON i.DocKey = r.DocKey AND i.TableCode = r.TableCode AND i.IsCopy = r.IsCopy AND i.PeriodKey = r.PeriodKey;
        INSERT INTO arc.TableRow WITH (TABLOCK) (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, IsDeleted, ModifiedAt)
        SELECT PeriodKey, Id, TableInstanceId, RowKey, No, IsDeleted, @t FROM #rows;
        INSERT INTO arc.CellValue WITH (TABLOCK) (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueRegistryEntryId, IsCalculated, IsEmpty)
        SELECT PeriodKey, Id, QColumn, TableDefId, Q, NULL, 0, 0 FROM #rows WHERE Q IS NOT NULL
        UNION ALL
        SELECT r.PeriodKey, r.Id, r.PermitColumn, r.TableDefId, NULL, e.Id, 0, 0
          FROM #rows AS r JOIN dic.RegistryEntry AS e ON e.RegistryDefId = @reg AND e.Code = r.Permit JOIN #n AS n ON n.No <= r.Permits;

        -- One result of a methodology for each row of the two documents of the price.
        INSERT INTO calc.Methodology (Code, NameL10n) VALUES (N'ARCPERMIT', N'{}');
        INSERT INTO calc.MethodologyVersion (MethodologyId, Version, Level, Status, CreatedAt, CreatedByUserId) VALUES (SCOPE_IDENTITY(), N'1', 0, 0, @t, 1);
        DECLARE @mv int = SCOPE_IDENTITY();
        INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
        SELECT d.ProjectId, 202600 + n.No, d.Id, N'Current', @t, @t FROM doc.Document AS d JOIN #n AS n ON n.No <= {{Months}} WHERE d.BusinessKey IN (N'HUNDRED', N'THOUSAND');
        INSERT INTO calc.CalculationResult (Id, PeriodKey, CalculationRunId, MethodologyVersionId, DocumentId, TableInstanceId, SourceRowKey, OutputCode, Value, UnitId)
        SELECT NEXT VALUE FOR calc.CalculationResultSeq, r.PeriodKey, u.Id, @mv, u.DocumentId, r.TableInstanceId, r.RowKey, N'OUT', r.No, (SELECT MIN(Id) FROM uom.Unit)
          FROM #rows AS r JOIN doc.Document AS d ON d.BusinessKey = r.DocKey JOIN calc.CalculationRun AS u ON u.DocumentId = d.Id AND u.PeriodKey = r.PeriodKey;

        -- The permit of the header: A, from February on B.
        INSERT INTO doc.DocumentHeaderValue (DocumentId, HeaderFieldDefId, ValueRegistryEntryId)
        SELECT d.Id, @field, e.Id FROM doc.Document AS d JOIN dic.RegistryEntry AS e ON e.RegistryDefId = @reg AND e.Code = N'A' WHERE d.BusinessKey = N'KINDS';
        INSERT INTO doc.PermitSegment (DocumentId, HeaderFieldDefId, ValidFrom, RegistryEntryId, CreatedAt, CreatedByUserId)
        SELECT d.Id, @field, '20260201', e.Id, @t, @user FROM doc.Document AS d JOIN dic.RegistryEntry AS e ON e.RegistryDefId = @reg AND e.Code = N'B' WHERE d.BusinessKey = N'KINDS';
        -- January was approved without the number of the year, so February shows it.
        INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status) SELECT d.Id, t.SheetId, 202601, 2 FROM doc.Document AS d JOIN @def AS t ON t.Layout = 1 WHERE d.BusinessKey = N'LATE';
        INSERT INTO wf.ApprovedLateColumn (ApprovalStateId, ColumnDefId) SELECT SCOPE_IDENTITY(), Q FROM @def WHERE Layout = 1;
        """;
}
