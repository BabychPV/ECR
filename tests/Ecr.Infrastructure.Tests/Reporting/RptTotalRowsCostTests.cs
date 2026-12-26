using System.Globalization;
using System.Xml.Linq;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// The kind of a row asks which rows are totals (<c>rpt.fn_TotalRows</c>). A cell costs a short search at most, never all dependencies of its row, and
/// a report that does not ask for the kind reads no formulas at all.
/// </summary>
/// <remarks>
/// On 388 thousand dependencies and 258 thousand cells <c>SELECT *</c> took 16 minutes. The size of the settings alone does not show it: with fresh
/// statistics the server reads them once by itself. It works them out for each cell where it expects few cells, so the tables of cells say here
/// that they hold one row. The settings are large, and their statistics are fresh.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait("Requirement", "F161")]
public sealed class RptTotalRowsCostTests(RptTotalRowsWorld world) : IClassFixture<RptTotalRowsWorld>
{
    /// <summary>The views, the names of the kind and of the document in them, and what a report took before the kind existed; the last two are of the generators.</summary>
    public static TheoryData<string, string, string, string> Views => new()
    {
        { "rpt.v_DocumentCells", "RowKind", "DocumentKey", "RowKey, ValueNumeric" },
        { "rpt.v_DocumentCellsByPermit", "RowKind", "DocumentKey", "RowKey, ValueNumeric" },
        { "rpt.v_TOTAL_S_A", "_RowKind", "_DocumentKey", "Q" },
        { "rpt.v_TOTAL_S_A_v1", "_RowKind", "_DocumentKey", "Q" },
    };

    /// <summary>
    /// Every second row is a total. Not "as many readings for one cell as for a thousand": only a function with a body gives that, and the server fills
    /// such a function for every report, also for one that does not ask for the kind (the last test). So where few cells are expected the question
    /// is asked for each cell, and what is held here is its price: the formula of the row, found by its index and never by going through all
    /// formulas, and the first dependency on another row.
    /// </summary>
    [Theory]
    [MemberData(nameof(Views))]
    public async Task A_cell_costs_a_short_search_where_the_server_expects_few_cells(string view, string kind, string key, string columns)
    {
        Assert.NotEmpty(columns);
        Assert.Equal("1|0", await world.ScalarAsync($"SELECT CONCAT(COUNT(*), N'|', SUM(IIF({kind} = N'Total', 1, 0))) FROM {view} WHERE {key} = N'ONE'"));
        Assert.Equal("1000|500", await world.ScalarAsync($"SELECT CONCAT(COUNT(*), N'|', SUM(IIF({kind} = N'Total', 1, 0))) FROM {view} WHERE {key} = N'THOUSAND'"));

        var one = await world.FormulasAsync($"SELECT * FROM {view} WHERE {key} = N'ONE'");
        var thousand = await world.FormulasAsync($"SELECT * FROM {view} WHERE {key} = N'THOUSAND'");

        Assert.True(thousand.ByRow > 0, $"SELECT * FROM {view}: the formula of a row is not searched by IX_FormulaDef_Row. {thousand}");
        Assert.True(thousand.Rows - one.Rows <= 2 * 1000, $"{view}: one cell {one}, a thousand {thousand}");
    }

    /// <summary>With fresh statistics many cells are expected: the formulas are gone through once at most, as before, not again for a branch or a cell.</summary>
    [Theory]
    [MemberData(nameof(Views))]
    public async Task The_formulas_are_gone_through_once_at_most_where_the_server_expects_many_cells(string view, string kind, string key, string columns)
    {
        Assert.NotEmpty(kind + columns);
        await world.ExpectManyCellsAsync();
        try
        {
            var thousand = await world.FormulasAsync($"SELECT * FROM {view} WHERE {key} = N'THOUSAND'");
            Assert.True(thousand.Rows <= RptTotalRowsWorld.Dependencies + 10_000, $"{view}: {thousand}");
        }
        finally
        {
            await world.ExpectFewCellsAsync();
        }
    }

    /// <summary>A report without the kind reads no formulas for it: the server leaves the set out.</summary>
    [Theory]
    [MemberData(nameof(Views))]
    public async Task A_report_without_the_kind_does_not_work_the_totals_out(string view, string kind, string key, string columns)
    {
        Assert.NotEmpty(kind);
        var without = await world.FormulasAsync($"SELECT {columns} FROM {view} WHERE {key} = N'THOUSAND'");
        Assert.True(without.Functions == 0 && without.Rows < RptTotalRowsWorld.Dependencies, $"{view}: {without}");
    }
}

/// <summary>A template of 1,000 rows, each second one a total of 600 others, with a document of one row and one of all.</summary>
public sealed class RptTotalRowsWorld : IAsyncLifetime
{
    /// <summary>Each of the 500 totals reads 600 cells.</summary>
    internal const int Dependencies = 300_000;

    private SqlServerFixture? _database;

    /// <inheritdoc />
    public async Task InitializeAsync()
    {
        _database = SqlServerFixture.WithOwnDatabase("_totals");
        await _database.InitializeAsync();
        await ExecuteAsync(World);
        await ExecuteAsync("EXEC rpt.usp_GenerateTemplateViews @MonthRouting = 0; EXEC rpt.usp_GenerateStableViews @MonthRouting = 0;");
        await ExecuteAsync("UPDATE STATISTICS cfg.FormulaDef; UPDATE STATISTICS cfg.FormulaDependency; UPDATE STATISTICS cfg.RowDef;");
        await ExpectFewCellsAsync();
    }

    internal Task ExpectFewCellsAsync()
        => ExecuteAsync("""
            UPDATE STATISTICS doc.TableInstance WITH ROWCOUNT = 1, PAGECOUNT = 1; UPDATE STATISTICS doc.TableRow WITH ROWCOUNT = 1, PAGECOUNT = 1;
            UPDATE STATISTICS doc.CellValue WITH ROWCOUNT = 1, PAGECOUNT = 1;
            """);

    internal Task ExpectManyCellsAsync()
        => ExecuteAsync("""
            DBCC UPDATEUSAGE (0, N'doc.TableInstance') WITH COUNT_ROWS, NO_INFOMSGS; DBCC UPDATEUSAGE (0, N'doc.TableRow') WITH COUNT_ROWS, NO_INFOMSGS;
            DBCC UPDATEUSAGE (0, N'doc.CellValue') WITH COUNT_ROWS, NO_INFOMSGS;
            UPDATE STATISTICS doc.TableInstance; UPDATE STATISTICS doc.TableRow; UPDATE STATISTICS doc.CellValue;
            """);

    /// <inheritdoc />
    public Task DisposeAsync() => _database?.DisposeAsync() ?? Task.CompletedTask;

    internal async Task<string?> ScalarAsync(string query)
    {
        await using var connection = new SqlConnection(_database!.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        command.CommandTimeout = 300;
        return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// How often the steps over the formulas and their dependencies ran, how many of their rows they read, how often the formula of a row was searched
    /// by IX_FormulaDef_Row, and how often the function was filled (a function with a body is a step of the plan, an inline one is not).
    /// </summary>
    internal async Task<(long Runs, long Rows, long ByRow, long Functions)> FormulasAsync(string query)
    {
        await using var connection = new SqlConnection(_database!.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = $"SET STATISTICS XML ON; {query} OPTION (RECOMPILE);";
        long runs = 0, rows = 0, byRow = 0, functions = 0;
        await using var reader = await command.ExecuteReaderAsync();
        do
        {
            while (await reader.ReadAsync())
            {
                if (reader.FieldCount > 1 || reader.GetValue(0) is not string text || !text.StartsWith("<ShowPlanXML", StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (var step in XDocument.Parse(text).Descendants().Where(e => e.Name.LocalName == "RelOp"))
                {
                    var source = step.Elements().SelectMany(e => e.Elements()).FirstOrDefault(e => e.Name.LocalName == "Object");
                    var table = (string?)source?.Attribute("Table");
                    var threads = step.Elements().Where(e => e.Name.LocalName == "RunTimeInformation").Elements().ToList();
                    if ((string?)step.Attribute("LogicalOp") == "Table-valued function" && table == "[fn_TotalRows]")
                    {
                        functions += threads.Sum(t => (long?)t.Attribute("ActualExecutions") ?? 0);
                    }
                    else if (table is "[FormulaDef]" or "[FormulaDependency]")
                    {
                        var ran = threads.Sum(t => (long?)t.Attribute("ActualExecutions") ?? 0);
                        runs += ran;
                        byRow += (string?)source!.Attribute("Index") == "[IX_FormulaDef_Row]" && (string?)step.Attribute("PhysicalOp") == "Index Seek" ? ran : 0;
                        rows += threads.Sum(t => Math.Max((long?)t.Attribute("ActualRowsRead") ?? 0, (long?)t.Attribute("ActualRows") ?? 0));
                    }
                }
            }
        }
        while (await reader.NextResultAsync());

        return (runs, rows, byRow, functions);
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(_database!.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }

    private static readonly string World = $$"""
        SET NOCOUNT ON; SET XACT_ABORT ON;
        DECLARE @t datetime2 = '2026-01-10', @v int, @s int, @a int, @reg int, @q int, @p int, @d bigint, @i bigint, @n int = 1;
        IF NOT EXISTS (SELECT 1 FROM doc.PeriodPolicy) INSERT INTO doc.PeriodPolicy (Code) VALUES (N'TOTAL');
        SELECT TOP (1000) IDENTITY(int, 1, 1) AS No INTO #n FROM sys.all_columns;
        INSERT INTO cfg.Template (Code, NameL10n, CreatedAt, CreatedByUserId) VALUES (N'TOTAL', N'{}', @t, 1);
        INSERT INTO cfg.TemplateVersion (TemplateId, Version, Status, CreatedAt, CreatedByUserId) VALUES (SCOPE_IDENTITY(), N'1', 0, @t, 1);
        SET @v = SCOPE_IDENTITY();
        INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal) VALUES (@v, N'S', N'{}', 1);
        SET @s = SCOPE_IDENTITY();
        INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode) VALUES (@s, N'A', N'{}', 1, 0, 0);
        SET @a = SCOPE_IDENTITY();
        INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType) VALUES (@a, N'Q', N'{}', 1, {{(int)CellDataType.Decimal}});
        SET @q = SCOPE_IDENTITY();
        INSERT INTO cfg.RowDef (TableDefId, RowKey, Ordinal, LabelL10n, RowKind) SELECT @a, CONCAT(N'R', No), No, N'{"en":"Row"}', {{(int)RowKind.Item}} FROM #n;
        INSERT INTO cfg.FormulaDef (TableDefId, Scope, RowDefId, Dialect, Expression, EvaluationOrder) SELECT @a, 1, Id, 0, N'x', 1 FROM cfg.RowDef WHERE TableDefId = @a AND Ordinal % 2 = 0;
        INSERT INTO cfg.FormulaDependency (SourceKind, FormulaDefId, DependsOnKind, TableDefId, RowKey, SortOrder)
        SELECT 0, f.Id, 0, @a, CONCAT(N'R', n.No * 2 - 1), n.No FROM cfg.FormulaDef AS f JOIN #n AS n ON n.No <= {{Dependencies}} / 500 WHERE f.TableDefId = @a;

        -- The permit stands in the header.
        INSERT INTO cfg.RegistryDef (Code, NameL10n) VALUES (N'TOTAL_PERMIT', N'{}');
        SET @reg = SCOPE_IDENTITY();
        INSERT INTO cfg.PermitTypeDef (Code, NameL10n, Category, HeaderRegistryDefId, Status, PublishedAt, PublishedByUserId)
        VALUES (N'TOTAL_PT', N'{}', 1, @reg, 1, @t, 1);
        INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, CreatedAt, CreatedByUserId) VALUES (@reg, N'PERMIT-1', N'{}', @t, 1);
        INSERT INTO cfg.HeaderFieldDef (TemplateVersionId, Code, LabelL10n, Ordinal, DataType, LookupRegistryDefId) VALUES (@v, N'PERMIT', N'{}', 1, {{(int)CellDataType.Lookup}}, @reg);
        UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = @t, PublishedByUserId = 1 WHERE Id = @v;

        INSERT INTO doc.Project (Code, NameL10n, PeriodStart, PeriodEnd, TemplateVersionId, PeriodKind, PeriodPolicyId, TimeZoneId, Status)
        VALUES (N'TOTAL', N'{}', '20260101', '20261231', @v, 0, (SELECT MIN(Id) FROM doc.PeriodPolicy), N'Asia/Atyrau', 1);
        SET @p = SCOPE_IDENTITY();
        INSERT INTO doc.Period (ProjectId, PeriodKey, Sequence, PeriodStart, PeriodEnd, State, ComputedOpenAt, ComputedGraceAt, ComputedCloseAt, StateChangedAt)
        VALUES (@p, 202601, 1, '20260101', '20260131', 0, @t, @t, @t, @t);
        WHILE @n <= 2
        BEGIN
            INSERT INTO doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId)
            VALUES (@p, IIF(@n = 1, N'ONE', N'THOUSAND'), @t, 1, @t, 1);
            SET @d = SCOPE_IDENTITY();
            SET @i = NEXT VALUE FOR doc.TableInstanceSeq;
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt) VALUES (202601, @i, @d, @a, @t, @t);
            INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, ModifiedAt)
            SELECT 202601, NEXT VALUE FOR doc.TableRowSeq, @i, rd.RowKey, rd.Id, rd.Ordinal, @t FROM cfg.RowDef AS rd WHERE rd.TableDefId = @a AND (@n = 2 OR rd.Ordinal = 1);
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsEmpty)
            SELECT 202601, r.Id, @q, @a, r.Ordinal, 0 FROM doc.TableRow AS r WHERE r.PeriodKey = 202601 AND r.TableInstanceId = @i;
            INSERT INTO doc.DocumentHeaderValue (DocumentId, HeaderFieldDefId, ValueRegistryEntryId)
            SELECT @d, h.Id, e.Id FROM cfg.HeaderFieldDef AS h JOIN dic.RegistryEntry AS e ON e.RegistryDefId = @reg WHERE h.TemplateVersionId = @v;
            SET @n += 1;
        END;
        """;
}
