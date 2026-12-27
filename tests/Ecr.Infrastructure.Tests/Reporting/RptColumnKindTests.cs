using System.Globalization;
using System.Xml.Linq;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// <c>ColumnKind</c> tells the months from what is added up from them. The answer lies in the formulas of the template, and a report must not go through
/// them for its cells.
/// </summary>
/// <remarks>
/// On 500 thousand dependencies the kind of 120 cells took 13.9 s, and a project of 800 cells did not end in 25 s where the server expected few cells.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait("Requirement", "F170")]
public sealed class RptColumnKindTests(RptColumnKindWorld world) : IClassFixture<RptColumnKindWorld>
{
    /// <summary>A thousand cells where the server expects few: the case in which it works a set out again for each cell.</summary>
    [Theory]
    [InlineData("SELECT * FROM rpt.v_DocumentCells WHERE DocumentKey = N'KINDS'")]
    [InlineData("SELECT ColumnKind, ValueNumeric FROM rpt.v_DocumentCells WHERE DocumentKey = N'KINDS'")]
    [InlineData("SELECT ColumnCode, ColumnKind FROM rpt.v_ColumnName WHERE TemplateCode = N'KINDS'")]
    public async Task The_kind_of_a_column_reads_no_formula(string query)
    {
        Assert.Equal("1200|400", await world.ScalarAsync(
            "SELECT CONCAT(COUNT(*), N'|', SUM(IIF(ColumnKind = N'Month', 1, 0))) FROM rpt.v_DocumentCells WHERE DocumentKey = N'KINDS'"));

        Assert.Equal(0, await world.FormulaRowsAsync(query));
    }

    /// <summary>A quarter of months, a year of quarters, a share of the year: added to the months, each of them counts them again.</summary>
    [Fact]
    public async Task What_is_made_of_months_is_told_however_long_the_way_is()
        => Assert.Equal(
            "M01=Month,M02=Month,PLAIN=Common,QUARTER=YearOfMonths,SHARE=YearOfMonths,YEAR=YearOfMonths",
            await world.KindsAsync("KINDS"));

    /// <summary>A version that was published later has its kinds as soon as its views are made; the versions beside it keep theirs.</summary>
    [Fact]
    public async Task A_version_published_later_gets_its_kinds_with_its_views()
    {
        await world.ExecuteAsync("UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = '2026-01-11', PublishedByUserId = 1 WHERE TemplateId = (SELECT Id FROM cfg.Template WHERE Code = N'KINDSLATER');");
        await world.ExecuteAsync("""
            DECLARE @v int = (SELECT v.Id FROM cfg.TemplateVersion AS v JOIN cfg.Template AS t ON t.Id = v.TemplateId WHERE t.Code = N'KINDSLATER');
            EXEC rpt.usp_GenerateTemplateViews @TemplateVersionId = @v, @MonthRouting = 0;
            """);

        Assert.Equal("M01=Month,PLAIN=Common,SUMUP=YearOfMonths", await world.KindsAsync("KINDSLATER"));
        Assert.StartsWith("M01=Month,M02=Month,PLAIN=Common", await world.KindsAsync("KINDS"), StringComparison.Ordinal);
    }
}

/// <summary>A small template with months, a document of 200 rows, and beside them a template of 200 thousand dependencies.</summary>
public sealed class RptColumnKindWorld : IAsyncLifetime
{
    private SqlServerFixture? _database;

    /// <inheritdoc />
    public async Task InitializeAsync()
    {
        _database = SqlServerFixture.WithOwnDatabase("_columnkind");
        await _database.InitializeAsync();
        await ExecuteAsync(World);
        await ExecuteAsync("EXEC rpt.usp_GenerateTemplateViews @MonthRouting = 0;");
        await ExecuteAsync("""
            UPDATE STATISTICS cfg.FormulaDef; UPDATE STATISTICS cfg.FormulaDependency; UPDATE STATISTICS cfg.ColumnDef;
            UPDATE STATISTICS doc.TableInstance WITH ROWCOUNT = 1, PAGECOUNT = 1; UPDATE STATISTICS doc.TableRow WITH ROWCOUNT = 1, PAGECOUNT = 1;
            UPDATE STATISTICS doc.CellValue WITH ROWCOUNT = 1, PAGECOUNT = 1;
            """);
    }

    /// <inheritdoc />
    public Task DisposeAsync() => _database?.DisposeAsync() ?? Task.CompletedTask;

    /// <summary>The columns of a template with their kinds, in the default language.</summary>
    internal Task<string?> KindsAsync(string template)
        => ScalarAsync($"""
            SELECT STUFF((SELECT N',' + n.ColumnCode + N'=' + ISNULL(n.ColumnKind, N'?') FROM rpt.v_ColumnName AS n
                           WHERE n.TemplateCode = N'{template}' AND n.Language = N'en' ORDER BY n.ColumnCode FOR XML PATH(N'')), 1, 1, N'')
            """);

    internal async Task<string?> ScalarAsync(string query)
    {
        await using var connection = new SqlConnection(_database!.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        command.CommandTimeout = 300;
        return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    /// <summary>How many rows of the formulas and their dependencies the steps of the plan read.</summary>
    internal async Task<long> FormulaRowsAsync(string query)
    {
        await using var connection = new SqlConnection(_database!.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = $"SET STATISTICS XML ON; {query} OPTION (RECOMPILE);";
        long rows = 0;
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
                    if ((string?)source?.Attribute("Table") is "[FormulaDef]" or "[FormulaDependency]")
                    {
                        rows += step.Elements().Where(e => e.Name.LocalName == "RunTimeInformation").Elements()
                            .Sum(t => Math.Max((long?)t.Attribute("ActualRowsRead") ?? 0, (long?)t.Attribute("ActualRows") ?? 0));
                    }
                }
            }
        }
        while (await reader.NextResultAsync());

        return rows;
    }

    internal async Task ExecuteAsync(string text)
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
        DECLARE @t datetime2 = '2026-01-10', @v int, @s int, @a int, @p int, @d bigint, @i bigint;
        IF NOT EXISTS (SELECT 1 FROM doc.PeriodPolicy) INSERT INTO doc.PeriodPolicy (Code) VALUES (N'KINDS');
        SELECT TOP (1000) IDENTITY(int, 1, 1) AS No INTO #n FROM sys.all_columns;

        -- M01 and M02 make QUARTER, QUARTER makes YEAR, YEAR makes SHARE; PLAIN is of no month.
        INSERT INTO cfg.Template (Code, NameL10n, CreatedAt, CreatedByUserId) VALUES (N'KINDS', N'{}', @t, 1);
        INSERT INTO cfg.TemplateVersion (TemplateId, Version, Status, CreatedAt, CreatedByUserId) VALUES (SCOPE_IDENTITY(), N'1', 0, @t, 1);
        SET @v = SCOPE_IDENTITY();
        INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal) VALUES (@v, N'S', N'{}', 1);
        SET @s = SCOPE_IDENTITY();
        INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode) VALUES (@s, N'A', N'{}', 1, 0, 0);
        SET @a = SCOPE_IDENTITY();
        INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType, IsMonthColumn, MonthNumber)
        SELECT @a, c.Code, N'{}', c.No, {{(int)CellDataType.Decimal}}, IIF(c.Mo IS NULL, 0, 1), c.Mo
          FROM (VALUES (1, N'M01', 1), (2, N'M02', 2), (3, N'QUARTER', NULL), (4, N'YEAR', NULL), (5, N'SHARE', NULL), (6, N'PLAIN', NULL)) AS c (No, Code, Mo);
        INSERT INTO cfg.FormulaDef (TableDefId, Scope, ColumnDefId, Dialect, Expression, EvaluationOrder)
        SELECT @a, 0, Id, 0, N'x', Ordinal FROM cfg.ColumnDef WHERE TableDefId = @a AND Ordinal BETWEEN 3 AND 5;
        INSERT INTO cfg.FormulaDependency (SourceKind, FormulaDefId, DependsOnKind, TableDefId, ColumnDefId, SortOrder)
        SELECT 0, f.Id, 0, @a, r.Id, r.Ordinal
          FROM cfg.FormulaDef AS f JOIN cfg.ColumnDef AS o ON o.Id = f.ColumnDefId
          JOIN cfg.ColumnDef AS r ON r.TableDefId = @a AND ((o.Ordinal = 3 AND r.Ordinal IN (1, 2)) OR (o.Ordinal > 3 AND r.Ordinal = o.Ordinal - 1))
         WHERE f.TableDefId = @a;
        INSERT INTO cfg.RowDef (TableDefId, RowKey, Ordinal, LabelL10n, RowKind) SELECT @a, CONCAT(N'R', No), No, N'{}', {{(int)RowKind.Item}} FROM #n WHERE No <= 200;
        UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = @t, PublishedByUserId = 1 WHERE Id = @v;

        INSERT INTO doc.Project (Code, NameL10n, PeriodStart, PeriodEnd, TemplateVersionId, PeriodKind, PeriodPolicyId, TimeZoneId, Status)
        VALUES (N'KINDS', N'{}', '20260101', '20261231', @v, 0, (SELECT MIN(Id) FROM doc.PeriodPolicy), N'Asia/Atyrau', 1);
        SET @p = SCOPE_IDENTITY();
        INSERT INTO doc.Period (ProjectId, PeriodKey, Sequence, PeriodStart, PeriodEnd, State, ComputedOpenAt, ComputedGraceAt, ComputedCloseAt, StateChangedAt)
        VALUES (@p, 202601, 1, '20260101', '20260131', 0, @t, @t, @t, @t);
        INSERT INTO doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId) VALUES (@p, N'KINDS', @t, 1, @t, 1);
        SET @d = SCOPE_IDENTITY();
        SET @i = NEXT VALUE FOR doc.TableInstanceSeq;
        INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt) VALUES (202601, @i, @d, @a, @t, @t);
        INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, ModifiedAt)
        SELECT 202601, NEXT VALUE FOR doc.TableRowSeq, @i, rd.RowKey, rd.Id, rd.Ordinal, @t FROM cfg.RowDef AS rd WHERE rd.TableDefId = @a;
        INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsEmpty)
        SELECT 202601, r.Id, c.Id, @a, r.Ordinal, 0 FROM doc.TableRow AS r JOIN cfg.ColumnDef AS c ON c.TableDefId = @a WHERE r.PeriodKey = 202601 AND r.TableInstanceId = @i;

        -- A version that is not published yet.
        INSERT INTO cfg.Template (Code, NameL10n, CreatedAt, CreatedByUserId) VALUES (N'KINDSLATER', N'{}', @t, 1);
        INSERT INTO cfg.TemplateVersion (TemplateId, Version, Status, CreatedAt, CreatedByUserId) VALUES (SCOPE_IDENTITY(), N'1', 0, @t, 1);
        INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal) VALUES (SCOPE_IDENTITY(), N'S', N'{}', 1);
        INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode) VALUES (SCOPE_IDENTITY(), N'A', N'{}', 1, 0, 0);
        SET @a = SCOPE_IDENTITY();
        INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType, IsMonthColumn, MonthNumber)
        VALUES (@a, N'M01', N'{}', 1, {{(int)CellDataType.Decimal}}, 1, 1), (@a, N'SUMUP', N'{}', 2, {{(int)CellDataType.Decimal}}, 0, NULL), (@a, N'PLAIN', N'{}', 3, {{(int)CellDataType.Decimal}}, 0, NULL);
        INSERT INTO cfg.FormulaDef (TableDefId, Scope, ColumnDefId, Dialect, Expression, EvaluationOrder) SELECT @a, 0, Id, 0, N'x', 1 FROM cfg.ColumnDef WHERE TableDefId = @a AND Code = N'SUMUP';
        INSERT INTO cfg.FormulaDependency (SourceKind, FormulaDefId, DependsOnKind, TableDefId, ColumnDefId, SortOrder)
        SELECT 0, f.Id, 0, @a, c.Id, 1 FROM cfg.FormulaDef AS f JOIN cfg.ColumnDef AS c ON c.TableDefId = @a AND c.Code = N'M01' WHERE f.TableDefId = @a;

        -- 200 thousand dependencies: 1,000 columns, each made of 200 others. The template stays a draft, so it costs the generator nothing.
        INSERT INTO cfg.Template (Code, NameL10n, CreatedAt, CreatedByUserId) VALUES (N'KINDSBIG', N'{}', @t, 1);
        INSERT INTO cfg.TemplateVersion (TemplateId, Version, Status, CreatedAt, CreatedByUserId) VALUES (SCOPE_IDENTITY(), N'1', 0, @t, 1);
        INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal) VALUES (SCOPE_IDENTITY(), N'S', N'{}', 1);
        INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode) VALUES (SCOPE_IDENTITY(), N'A', N'{}', 1, 0, 0);
        SET @a = SCOPE_IDENTITY();
        INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType) SELECT @a, CONCAT(N'C', No), N'{}', No, {{(int)CellDataType.Decimal}} FROM #n;
        INSERT INTO cfg.FormulaDef (TableDefId, Scope, ColumnDefId, Dialect, Expression, EvaluationOrder) SELECT @a, 0, Id, 0, N'x', Ordinal FROM cfg.ColumnDef WHERE TableDefId = @a;
        INSERT INTO cfg.FormulaDependency (SourceKind, FormulaDefId, DependsOnKind, TableDefId, ColumnDefId, SortOrder)
        SELECT 0, f.Id, 0, @a, r.Id, r.Ordinal FROM cfg.FormulaDef AS f JOIN cfg.ColumnDef AS r ON r.TableDefId = @a AND r.Ordinal <= 200 WHERE f.TableDefId = @a;
        """;
}
