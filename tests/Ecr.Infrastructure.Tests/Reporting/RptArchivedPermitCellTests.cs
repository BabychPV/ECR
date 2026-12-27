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
/// months (<see cref="RptPermitCellCostTests"/>), only worked out for the whole set, as the archive is a columnstore.
/// </summary>
/// <remarks>
/// Mutation: <c>05-rpt-views.sql | MAX(bi.PeriodKey * | MIN(bi.PeriodKey *</c> (both places) gives the permit of the first month.
/// Mutation: <c>05-rpt-views.sql | (SELECT TOP (9223372036854775807) bi.DocumentId | (SELECT bi.DocumentId</c> turns the test of F249 red.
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
    /// Rows and not pages: the pages of a columnstore are not told by step. Measured on a server of 2019 with this data: every table of the archive is
    /// read once, 7,672 rows for a hundred and 9,472 for a thousand; made to go row by row it takes 7.8 million for a hundred.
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
    /// F249: the permits of the year are worked out once for the whole report, whatever joins the server prefers. A server of 2025 worked them out anew
    /// for each shown row and read all rows of the archive each time: a million pages and more than a minute for a thousand rows.
    /// </summary>
    /// <remarks>
    /// The report of one document is measured with the joins the server chooses. A report of the whole month is measured without the hash join, so that every
    /// version of the server shows what the TOP is for: one that expects many rows keeps the year it has worked out. For one document it expects a single
    /// row and keeps nothing: with the hint a server of 2019 went through the year 100 times for 100 rows, though its own choice is a hash join and one time.
    /// Measured on 2019 and 2025: 3,118 rows for each of the two documents, 37,225 for the month, which is every row once; without the TOP 480,000.
    /// </remarks>
    [Fact]
    [Trait("Requirement", "F249")]
    public async Task The_permits_of_an_archived_year_are_worked_out_once_and_not_for_each_shown_row()
    {
        await world.ExpectAsync(fewRows: false);

        var (few, takenForFew) = await world.RowsTakenAsync("HUNDRED", alias: "[br]");
        var (many, takenForMany) = await world.RowsTakenAsync("THOUSAND", alias: "[br]");
        var (month, takenForMonth) = await world.RowsTakenAsync(null, "LOOP JOIN", "[br]");

        output.WriteLine($"{takenForFew} rows of the archive for {few} shown, {takenForMany} for {many}, {takenForMonth} for {month} of a month without the hash join");
        Assert.Equal((100, 1000, 2000), (few, many, month));
        Assert.True(takenForFew > 0, "The step that reads the rows of the year was not found in the plan.");
        Assert.Equal(takenForFew, takenForMany);
        Assert.InRange(takenForMonth, 1, await world.RowsKeptAsync());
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
    internal async Task<(int Shown, long Taken)> RowsTakenAsync(string? document, string? hint = null, string? alias = null)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText =
            "SET STATISTICS XML ON; SELECT * FROM rpt.v_DocumentCellsByPermit WHERE "
            + (document is null ? "DocumentKey LIKE N'OTHER%'" : "DocumentKey = @document") + " AND PeriodKey = 202601 "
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
