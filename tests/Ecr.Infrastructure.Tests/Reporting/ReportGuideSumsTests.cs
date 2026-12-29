// tests/Ecr.Infrastructure.Tests/Reporting/ReportGuideSumsTests.cs
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// The guide for authors of reports (<c>docs/admin/admin-guide.md</c>, 13.7) shows how to add up without counting anything twice. Every query is taken
/// from the page and runs on invented data; the answer must be the one below, and the table printed under the query must say the same.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait("Requirement", "F162")]
public sealed partial class ReportGuideSumsTests : IAsyncLifetime
{
    /// <summary>What each query of the page answers, in the order of the page.</summary>
    private static readonly Dictionary<string, string[]> Answers = new(StringComparer.Ordinal)
    {
        ["total-rows"] = ["202601 | 30", "202602 | 32"],
        ["sheet-copies"] = ["Air emissions 1 | 2 | 30", "Air emissions 2 | 0 | 5"],
        ["join-copies"] = ["BOILER_1 | 1 | 10 | 30", "BOILER_1 | 2 | 5 | 5", "BOILER_2 | 1 | 20 | 30"],
        ["column-names"] = ["202601 | Nitrogen oxides | t | 30", "202602 | Nitrogen oxides | t | 32"],
        ["units"] = ["202601 | Diesel | t | 3", "202601 | Petrol | kg | 500", "202602 | Diesel | t | 2"],
        ["empty-rows"] = ["202601 | 1 | 4", "202602 | 2 | 35"],
        ["permits"] = ["PERMIT-1 | 19", "PERMIT-2 | 20"],
        ["permits-formulas"] = ["PERMIT-1 | 8", "PERMIT-2 | 70"],
        ["year-sheet"] = ["202601 | Oily waste | 1", "202601 | Plastic | 10", "202602 | Oily waste | 2", "202602 | Plastic | 20", "202603 | Oily waste | 4"],
        ["results"] = ["202601 | BOILER_NOX | NOX_KG | kg | 2000", "202601 | BOILER_NOX | NOX_T | t | 2"],
    };

    private readonly SqlServerFixture _sql = SqlServerFixture.WithOwnDatabase("_guide");

    public Task InitializeAsync() => _sql.InitializeAsync();

    public Task DisposeAsync() => _sql.DisposeAsync();

    [Fact]
    public async Task Every_query_of_the_page_gives_the_numbers_printed_under_it()
    {
        var examples = Examples(Page());
        Assert.Equal(Answers.Keys, examples.Select(e => e.Name));
        await ReadAsync(World);
        await ReadAsync("EXEC rpt.usp_GenerateTemplateViews @MonthRouting = 0; EXEC rpt.usp_GenerateStableViews @MonthRouting = 0;");

        var wrong = new List<string>();
        foreach (var (name, query, table) in examples)
        {
            // An account for reports reads the schema rpt and nothing else.
            var foreign = QueryObject().Matches(query).Select(m => m.Groups[1].Value).Where(s => s != "rpt").ToList();
            Assert.True(foreign.Count == 0, $"{name} reads {string.Join(", ", foreign)}");

            var answer = await ReadAsync(query);
            if (!Answers[name].SequenceEqual(answer))
            {
                wrong.Add($"{name}: expected [{string.Join("; ", Answers[name])}], the query gives [{string.Join("; ", answer)}]");
            }

            if (!Answers[name].SequenceEqual(table))
            {
                wrong.Add($"{name}: expected [{string.Join("; ", Answers[name])}], the page prints [{string.Join("; ", table)}]");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>
    /// The editor of data sets joins another table by the document and the period; the keys are the author's. A copy of the sheet has the same row
    /// keys, so the text beside the keys must name the column that tells the copies apart, or the rows are doubled.
    /// </summary>
    [Theory]
    [InlineData("en")]
    [InlineData("ru")]
    [InlineData("kz")]
    public async Task The_text_beside_the_keys_of_a_join_names_the_copy_of_the_sheet(string language)
    {
        var text = Assert.Single(await ReadAsync(
            $"SELECT Value FROM sys_ecr.UiString WHERE [Key] = N'reportDatasets.joins.templateTableHint' AND LanguageCode = N'{language}'"));

        Assert.Contains("_RowKey", text, StringComparison.Ordinal);
        Assert.Contains("_SheetCopyOrdinal", text, StringComparison.Ordinal);
    }

    /// <summary>The examples of the page: a mark with the name, the query, and the table of the answer.</summary>
    private static List<(string Name, string Query, List<string> Table)> Examples(string page)
        => [.. Example().Matches(page).Select(m => (
            m.Groups["name"].Value,
            m.Groups["query"].Value,
            m.Groups["rows"].Value.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(r => r.Trim().Trim('|').Trim()).ToList()))];

    [GeneratedRegex(@"<!-- sum-example: (?<name>[a-z-]+) -->\s+```sql\n(?<query>.*?)```\s+\|[^\n]*\n\|[ :|-]+\n(?<rows>(?:\|[^\n]*(?:\n|$))+)", RegexOptions.Singleline)]
    private static partial Regex Example();

    [GeneratedRegex(@"\b(?:FROM|JOIN)\s+(\w+)\.", RegexOptions.IgnoreCase)]
    private static partial Regex QueryObject();

    private static string Page()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(directory.FullName, "docs", "admin", "admin-guide.md")).ReplaceLineEndings("\n");
    }

    private async Task<List<string>> ReadAsync(string text)
    {
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = text;
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        do
        {
            while (await reader.ReadAsync())
            {
                rows.Add(string.Join(" | ", Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetValue(i) switch
                {
                    decimal number => number.ToString("0.####", CultureInfo.InvariantCulture),
                    var value => Convert.ToString(value, CultureInfo.InvariantCulture),
                })));
            }
        }
        while (await reader.NextResultAsync());

        return rows;
    }

    /// <summary>
    /// Invented: a monthly sheet with boilers (rows of the template), fuels (rows of a registry) and flaring (rows of events), a copy of the sheet, a
    /// permit that changes on 16 February, a year sheet of wastes, and one calculation. Two projects use the monthly version.
    /// </summary>
    private const string World = """
        SET NOCOUNT ON; SET XACT_ABORT ON;
        DECLARE @u int = 1, @now datetime2 = '2026-04-01', @policy int = (SELECT MIN(Id) FROM doc.PeriodPolicy),
                @t int = (SELECT Id FROM uom.Unit WHERE Code = 't'), @kg int = (SELECT Id FROM uom.Unit WHERE Code = 'kg');
        IF @policy IS NULL
        BEGIN
            INSERT doc.PeriodPolicy (Code) VALUES ('GUIDE');
            SET @policy = SCOPE_IDENTITY();
        END;

        INSERT cfg.RegistryDef (Code, NameL10n) VALUES ('GD_FUEL', N'{"en":"Fuels"}'), ('GD_WASTE', N'{"en":"Wastes"}'), ('GD_PERMIT', N'{"en":"Permits"}');
        DECLARE @fuels int = (SELECT Id FROM cfg.RegistryDef WHERE Code = 'GD_FUEL'), @wasteKinds int = (SELECT Id FROM cfg.RegistryDef WHERE Code = 'GD_WASTE'),
                @permits int = (SELECT Id FROM cfg.RegistryDef WHERE Code = 'GD_PERMIT');
        INSERT dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, ValidFrom, ValidTo, CreatedAt, CreatedByUserId)
        VALUES (@fuels, 'DIESEL', N'{"en":"Diesel"}', NULL, NULL, @now, @u), (@fuels, 'PETROL', N'{"en":"Petrol"}', NULL, NULL, @now, @u),
               (@wasteKinds, 'OILY', N'{"en":"Oily waste"}', NULL, NULL, @now, @u), (@wasteKinds, 'PLASTIC', N'{"en":"Plastic"}', NULL, NULL, @now, @u),
               (@permits, 'PERMIT-1', N'{"en":"North, until February"}', '2026-01-01', '2026-02-16', @now, @u),
               (@permits, 'PERMIT-2', N'{"en":"North, from February"}', '2026-02-16', '2028-01-01', @now, @u);
        DECLARE @diesel int = (SELECT Id FROM dic.RegistryEntry WHERE RegistryDefId = @fuels AND Code = 'DIESEL'),
                @petrol int = (SELECT Id FROM dic.RegistryEntry WHERE RegistryDefId = @fuels AND Code = 'PETROL'),
                @oily int = (SELECT Id FROM dic.RegistryEntry WHERE RegistryDefId = @wasteKinds AND Code = 'OILY'),
                @plastic int = (SELECT Id FROM dic.RegistryEntry WHERE RegistryDefId = @wasteKinds AND Code = 'PLASTIC'),
                @p1 int = (SELECT Id FROM dic.RegistryEntry WHERE RegistryDefId = @permits AND Code = 'PERMIT-1'),
                @p2 int = (SELECT Id FROM dic.RegistryEntry WHERE RegistryDefId = @permits AND Code = 'PERMIT-2');
        INSERT cfg.PermitTypeDef (Code, NameL10n, Category, HeaderRegistryDefId, Status, PublishedAt, PublishedByUserId)
        VALUES ('GD_AIR', N'{"en":"Air permit"}', 0, @permits, 1, @now, @u);

        INSERT cfg.Template (Code, NameL10n, CreatedAt, CreatedByUserId) VALUES ('AIR_MONTH', N'{"en":"Air, by month"}', @now, @u), ('WASTE_YEAR', N'{"en":"Wastes of a year"}', @now, @u);
        DECLARE @air int = (SELECT Id FROM cfg.Template WHERE Code = 'AIR_MONTH'), @waste int = (SELECT Id FROM cfg.Template WHERE Code = 'WASTE_YEAR');
        INSERT cfg.TemplateVersion (TemplateId, Version, Status, Layout, CreatedAt, CreatedByUserId) VALUES (@air, '1', 0, 0, @now, @u), (@waste, '1', 0, 1, @now, @u);
        DECLARE @airV int = (SELECT Id FROM cfg.TemplateVersion WHERE TemplateId = @air), @wasteV int = (SELECT Id FROM cfg.TemplateVersion WHERE TemplateId = @waste);
        INSERT cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal, IsCopyable) VALUES (@airV, 'AIR', N'{"en":"Air emissions"}', 1, 1), (@wasteV, 'WASTE', N'{"en":"Wastes"}', 1, 0);
        DECLARE @airS int = (SELECT Id FROM cfg.SheetDef WHERE TemplateVersionId = @airV), @wasteS int = (SELECT Id FROM cfg.SheetDef WHERE TemplateVersionId = @wasteV);
        INSERT cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode)
        VALUES (@airS, 'BOILERS', N'{"en":"Boilers"}', 1, 3, 0), (@airS, 'FUEL', N'{"en":"Fuel"}', 2, 3, 1), (@airS, 'FLARING', N'{"en":"Flaring"}', 3, 3, 1),
               (@wasteS, 'BY_MONTH', N'{"en":"Wastes by month"}', 1, 0, 0);
        DECLARE @boilers int = (SELECT Id FROM cfg.TableDef WHERE SheetDefId = @airS AND Code = 'BOILERS'), @fuel int = (SELECT Id FROM cfg.TableDef WHERE SheetDefId = @airS AND Code = 'FUEL'),
                @flaring int = (SELECT Id FROM cfg.TableDef WHERE SheetDefId = @airS AND Code = 'FLARING'), @byMonth int = (SELECT Id FROM cfg.TableDef WHERE SheetDefId = @wasteS);
        INSERT cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType, UnitId, LookupRegistryDefId, IsMonthColumn, MonthNumber)
        VALUES (@boilers, 'NOX', N'{"en":"Nitrogen oxides"}', 1, 2, @t, NULL, 0, NULL),
               (@fuel, 'KIND', N'{"en":"Fuel"}', 1, 5, NULL, @fuels, 0, NULL), (@fuel, 'QUANTITY', N'{"en":"Quantity"}', 2, 2, NULL, NULL, 0, NULL), (@fuel, 'UNIT', N'{"en":"Unit"}', 3, 7, NULL, NULL, 0, NULL),
               (@flaring, 'PERMIT', N'{"en":"Permit"}', 1, 5, NULL, @permits, 0, NULL), (@flaring, 'GAS', N'{"en":"Gas burned"}', 2, 2, @t, NULL, 0, NULL),
               (@flaring, 'CARBON', N'{"en":"Carbon dioxide"}', 3, 6, @t, NULL, 0, NULL),
               (@byMonth, 'KIND', N'{"en":"Waste"}', 1, 5, NULL, @wasteKinds, 0, NULL), (@byMonth, 'WEIGHT_M01', N'{"en":"January"}', 2, 2, @t, NULL, 1, 1),
               (@byMonth, 'WEIGHT_M02', N'{"en":"February"}', 3, 2, @t, NULL, 1, 2), (@byMonth, 'WEIGHT_M03', N'{"en":"March"}', 4, 2, @t, NULL, 1, 3),
               (@byMonth, 'YEAR_TOTAL', N'{"en":"Year"}', 5, 2, @t, NULL, 0, NULL);
        INSERT cfg.RowDef (TableDefId, RowKey, Ordinal, LabelL10n, RowKind)
        VALUES (@boilers, 'BOILER_1', 1, N'{"en":"Boiler 1"}', 1), (@boilers, 'BOILER_2', 2, N'{"en":"Boiler 2"}', 1), (@boilers, 'TOTAL', 3, N'{"en":"Total"}', 2),
               (@byMonth, 'WASTE_1', 1, N'{"en":"Waste 1"}', 1), (@byMonth, 'WASTE_2', 2, N'{"en":"Waste 2"}', 1), (@byMonth, 'TOTAL', 3, N'{"en":"Total"}', 2);
        UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = @now, PublishedByUserId = @u WHERE Id IN (@airV, @wasteV);

        INSERT doc.Project (Code, NameL10n, PeriodStart, PeriodEnd, TemplateVersionId, PeriodKind, PeriodPolicyId, TimeZoneId, Status, Year)
        VALUES ('PLANT_A', N'{"en":"Plant A"}', '2026-01-01', '2026-12-31', @airV, 0, @policy, 'UTC', 1, 2026),
               ('PLANT_B', N'{"en":"Plant B"}', '2026-01-01', '2026-12-31', @airV, 0, @policy, 'UTC', 1, 2026),
               ('PLANT_C', N'{"en":"Plant C"}', '2026-01-01', '2026-12-31', @wasteV, 0, @policy, 'UTC', 1, 2026);
        DECLARE @a int = (SELECT Id FROM doc.Project WHERE Code = 'PLANT_A'), @b int = (SELECT Id FROM doc.Project WHERE Code = 'PLANT_B'), @c int = (SELECT Id FROM doc.Project WHERE Code = 'PLANT_C');
        INSERT doc.ProjectTemplate (ProjectId, TemplateId, CurrentTemplateVersionId) VALUES (@a, @air, @airV), (@b, @air, @airV), (@c, @waste, @wasteV);
        INSERT doc.Period (ProjectId, PeriodKey, Sequence, PeriodStart, PeriodEnd, State, ComputedOpenAt, ComputedGraceAt, ComputedCloseAt, StateChangedAt)
        SELECT p.Id, 202600 + m.n, m.n, DATEFROMPARTS(2026, m.n, 1), EOMONTH(DATEFROMPARTS(2026, m.n, 1)), 1, @now, @now, @now, @now
          FROM (VALUES (@a), (@b), (@c)) AS p (Id) CROSS JOIN (VALUES (1), (2), (3)) AS m (n);
        INSERT doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
        VALUES (@a, 'AIR-A', @now, @u, @now, @u, @air), (@c, 'WASTE-C', @now, @u, @now, @u, @waste);
        DECLARE @airD bigint = (SELECT Id FROM doc.Document WHERE BusinessKey = 'AIR-A'), @wasteD bigint = (SELECT Id FROM doc.Document WHERE BusinessKey = 'WASTE-C');
        INSERT doc.DocumentSheet (DocumentId, SheetDefId) VALUES (@airD, @airS);
        DECLARE @original bigint = SCOPE_IDENTITY();
        INSERT doc.DocumentSheet (DocumentId, SheetDefId, CopyOfId, CopyOrdinal) VALUES (@airD, @airS, @original, 2);
        DECLARE @copy bigint = SCOPE_IDENTITY();

        INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
        SELECT 202600 + m.n, 9000000 + m.n * 100 + x.n, x.DocumentId, x.TableDefId, @now, @now, x.SheetCopyId
          FROM (VALUES (1), (2), (3)) AS m (n)
         CROSS JOIN (VALUES (1, @airD, @boilers, NULL), (2, @airD, @fuel, NULL), (3, @airD, @flaring, NULL), (4, @wasteD, @byMonth, NULL), (5, @airD, @boilers, @copy)) AS x (n, DocumentId, TableDefId, SheetCopyId)
         WHERE x.n <> 5 OR m.n = 1;
        INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, ModifiedAt)
        SELECT i.PeriodKey, i.Id * 100 + r.Ordinal, i.Id, r.RowKey, r.Id, r.Ordinal, @now FROM doc.TableInstance AS i JOIN cfg.RowDef AS r ON r.TableDefId = i.TableDefId WHERE i.DocumentId IN (@airD, @wasteD)
        UNION ALL
        SELECT i.PeriodKey, i.Id * 100 + x.n, i.Id, CONCAT('row-', x.n), NULL, x.n, @now FROM doc.TableInstance AS i CROSS JOIN (VALUES (1), (2)) AS x (n) WHERE i.TableDefId IN (@fuel, @flaring);

        DECLARE @cells TABLE (TableDefId int, Code nvarchar(20), RowKey nvarchar(20), M int, Number decimal(28, 6), EntryId int, UnitId int, Calculated bit, IsCopy bit);
        INSERT @cells
        VALUES (@boilers, 'NOX', 'BOILER_1', 1, 10, NULL, NULL, 0, 0), (@boilers, 'NOX', 'BOILER_2', 1, 20, NULL, NULL, 0, 0), (@boilers, 'NOX', 'TOTAL', 1, 30, NULL, NULL, 1, 0),
               (@boilers, 'NOX', 'BOILER_1', 1, 5, NULL, NULL, 0, 1), (@boilers, 'NOX', 'TOTAL', 1, 5, NULL, NULL, 1, 1),
               (@boilers, 'NOX', 'BOILER_1', 2, 12, NULL, NULL, 0, 0), (@boilers, 'NOX', 'BOILER_2', 2, 20, NULL, NULL, 0, 0), (@boilers, 'NOX', 'TOTAL', 2, 32, NULL, NULL, 1, 0),
               (@boilers, 'NOX', 'BOILER_1', 3, 100, NULL, NULL, 0, 0), (@boilers, 'NOX', 'TOTAL', 3, 100, NULL, NULL, 1, 0),
               (@fuel, 'KIND', 'row-1', 1, NULL, @diesel, NULL, 0, 0), (@fuel, 'QUANTITY', 'row-1', 1, 3, NULL, NULL, 0, 0), (@fuel, 'UNIT', 'row-1', 1, NULL, NULL, @t, 0, 0),
               (@fuel, 'KIND', 'row-2', 1, NULL, @petrol, NULL, 0, 0), (@fuel, 'QUANTITY', 'row-2', 1, 500, NULL, NULL, 0, 0), (@fuel, 'UNIT', 'row-2', 1, NULL, NULL, @kg, 0, 0),
               (@fuel, 'KIND', 'row-1', 2, NULL, @diesel, NULL, 0, 0), (@fuel, 'QUANTITY', 'row-1', 2, 2, NULL, NULL, 0, 0), (@fuel, 'UNIT', 'row-1', 2, NULL, NULL, @t, 0, 0),
               (@flaring, 'PERMIT', 'row-1', 1, NULL, @p1, NULL, 0, 0), (@flaring, 'GAS', 'row-1', 1, 4, NULL, NULL, 0, 0),
               (@flaring, 'PERMIT', 'row-1', 2, NULL, @p1, NULL, 0, 0), (@flaring, 'GAS', 'row-1', 2, 28, NULL, NULL, 0, 0),
               (@flaring, 'PERMIT', 'row-2', 2, NULL, @p2, NULL, 0, 0), (@flaring, 'GAS', 'row-2', 2, 7, NULL, NULL, 0, 0),
               (@flaring, 'CARBON', 'row-1', 1, 8, NULL, NULL, 1, 0), (@flaring, 'CARBON', 'row-1', 2, 56, NULL, NULL, 1, 0), (@flaring, 'CARBON', 'row-2', 2, 14, NULL, NULL, 1, 0),
               (@byMonth, 'KIND', 'WASTE_1', 1, NULL, @oily, NULL, 0, 0), (@byMonth, 'KIND', 'WASTE_2', 1, NULL, @plastic, NULL, 0, 0),
               (@byMonth, 'WEIGHT_M01', 'WASTE_1', 1, 1, NULL, NULL, 0, 0), (@byMonth, 'WEIGHT_M01', 'WASTE_2', 1, 10, NULL, NULL, 0, 0), (@byMonth, 'WEIGHT_M01', 'TOTAL', 1, 11, NULL, NULL, 1, 0),
               (@byMonth, 'WEIGHT_M02', 'WASTE_1', 2, 2, NULL, NULL, 0, 0), (@byMonth, 'WEIGHT_M02', 'WASTE_2', 2, 20, NULL, NULL, 0, 0), (@byMonth, 'WEIGHT_M02', 'TOTAL', 2, 22, NULL, NULL, 1, 0),
               (@byMonth, 'WEIGHT_M03', 'WASTE_1', 3, 4, NULL, NULL, 0, 0), (@byMonth, 'WEIGHT_M03', 'TOTAL', 3, 4, NULL, NULL, 1, 0),
               (@byMonth, 'YEAR_TOTAL', 'WASTE_1', 1, 7, NULL, NULL, 1, 0), (@byMonth, 'YEAR_TOTAL', 'WASTE_2', 1, 30, NULL, NULL, 1, 0), (@byMonth, 'YEAR_TOTAL', 'TOTAL', 1, 37, NULL, NULL, 1, 0);
        INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueRegistryEntryId, ValueUnitId, IsCalculated)
        SELECT i.PeriodKey, r.Id, cd.Id, i.TableDefId, x.Number, x.EntryId, x.UnitId, x.Calculated
          FROM @cells AS x
          JOIN doc.TableInstance AS i ON i.TableDefId = x.TableDefId AND i.PeriodKey = 202600 + x.M AND x.IsCopy = CASE WHEN i.SheetCopyId IS NULL THEN 0 ELSE 1 END
          JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = x.RowKey
          JOIN cfg.ColumnDef AS cd ON cd.TableDefId = x.TableDefId AND cd.Code = x.Code;

        DECLARE @permitC int = (SELECT Id FROM cfg.ColumnDef WHERE TableDefId = @flaring AND Code = 'PERMIT'), @gasC int = (SELECT Id FROM cfg.ColumnDef WHERE TableDefId = @flaring AND Code = 'GAS');
        INSERT doc.PermitSegment (DocumentId, TableDefId, ColumnDefId, RowKey, ValidFrom, RegistryEntryId, CreatedAt, CreatedByUserId)
        VALUES (@airD, @flaring, @permitC, 'row-1', '2026-01-01', @p1, @now, @u), (@airD, @flaring, @permitC, 'row-1', '2026-02-16', @p2, @now, @u);
        INSERT doc.CellPermitPart (PeriodKey, DocumentId, TableDefId, RowKey, ColumnDefId, PartNo, RegistryEntryId, DayFrom, DayTo, ValueNumeric)
        VALUES (202602, @airD, @flaring, 'row-1', @gasC, 1, @p1, '2026-02-01', '2026-02-15', 15), (202602, @airD, @flaring, 'row-1', @gasC, 2, @p2, '2026-02-16', '2026-02-28', 13);
        INSERT wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status)
        VALUES (@airD, @airS, 202601, 2), (@airD, @airS, 202602, 2), (@wasteD, @wasteS, 202601, 2), (@wasteD, @wasteS, 202602, 2), (@wasteD, @wasteS, 202603, 2);

        INSERT calc.Methodology (Code, NameL10n) VALUES ('BOILER_NOX', N'{"en":"Nitrogen oxides of boilers"}');
        DECLARE @method int = SCOPE_IDENTITY();
        INSERT calc.MethodologyVersion (MethodologyId, Version, Level, Status, CreatedAt, CreatedByUserId, EffectiveFrom) VALUES (@method, '1', 0, 0, @now, @u, '2026-01-01');
        DECLARE @methodV int = SCOPE_IDENTITY();
        INSERT calc.CalculationRun (ProjectId, PeriodKey, Status, StartedAt, FinishedAt, DocumentId) VALUES (@a, 202601, 'Current', @now, @now, @airD);
        DECLARE @run bigint = SCOPE_IDENTITY();
        INSERT calc.CalculationResult (Id, PeriodKey, CalculationRunId, MethodologyVersionId, DocumentId, SourceRowKey, OutputCode, Value, UnitId, Kind, TableInstanceId)
        VALUES (900001, 202601, @run, @methodV, @airD, 'BOILER_1', 'NOX_T', 2, @t, 0, 9000101), (900002, 202601, @run, @methodV, @airD, 'BOILER_1', 'NOX_KG', 2000, @kg, 0, 9000101),
               (900003, 202601, @run, @methodV, @airD, 'BOILER_1', 'STEP_1', 50, @kg, 1, 9000101);
        """;
}
