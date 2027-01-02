using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F170: a report takes names, not codes: states and kinds, records, units, sheets and columns have a name in every active language, and a
/// column says whether its number is of a month, added up from months or of neither, so months and their totals are not added together.
/// </summary>
/// <remarks>
/// A database of its own: the invented fourth language (xd) and the codes of both templates exist nowhere else, so a language, a template or a
/// registry written into the views would leave their names empty.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait("Requirement", "F170")]
public sealed class RptNameViewTests(RptNameWorld world) : IClassFixture<RptNameWorld>
{
    private static readonly string[] Languages = ["en", "kz", "ru", "xd"];

    private static readonly string[] Views = ["v_TNA_S_A", "v_TNA_S_A_v1", "v_TNB_S_A", "v_TNB_S_A_v1"];

    /// <summary>The numbers of the application, each with one name for a language: a new member of an enum without a name is red here.</summary>
    [Fact]
    public async Task Every_state_and_kind_has_one_name_in_every_active_language()
    {
        var expected = new List<string>();
        void Add<T>(string kind) where T : struct, Enum
            => expected.AddRange(Enum.GetValues<T>().Select(v => $"{kind}|{Convert.ToByte(v, CultureInfo.InvariantCulture)}|{v}"));
        Add<DocumentStatus>("Sheet");
        Add<PeriodState>("Period");
        Add<ProjectStatus>("Project");
        Add<TemplateVersionStatus>("Version");
        Add<RowKind>("RowKind");
        Add<CalculationResultKind>("ResultKind");
        expected.AddRange(["RowKind||Total", "ColumnKind||Month", "ColumnKind||YearOfMonths", "ColumnKind||Common"]);
        expected.AddRange(["Permit||Draft", "Permit||Active", "Permit||Expired", "Permit||NotStarted"]);

        foreach (var language in Languages)
        {
            Assert.Equal(
                expected.Order(StringComparer.Ordinal),
                (await world.RowsAsync($"SELECT Kind, Value, Code FROM rpt.v_StateName WHERE Language = '{language}' AND Name <> N''")).Order(StringComparer.Ordinal));
        }

        Assert.Equal([$"{expected.Count * Languages.Length}"], await world.RowsAsync("SELECT COUNT(*) FROM rpt.v_StateName"));
    }

    /// <summary>The text is the one the application shows in that language; a language without the text takes that of the default language.</summary>
    [Fact]
    public async Task A_state_is_named_by_the_text_of_the_application_in_its_own_language()
    {
        Assert.Equal(
            await world.RowsAsync($"""
                SELECT l.Code, COALESCE((SELECT u.Value FROM sys_ecr.UiString AS u WHERE u.[Key] = N'status.sheet.Approved' AND u.LanguageCode = l.Code),
                                        (SELECT u.Value FROM sys_ecr.UiString AS u WHERE u.[Key] = N'status.sheet.Approved' AND u.LanguageCode = N'en'))
                  FROM sys_ecr.Language AS l ORDER BY l.Code
                """),
            await world.RowsAsync("SELECT Language, Name FROM rpt.v_StateName WHERE Kind = N'Sheet' AND Value = 2 ORDER BY Language"));

        // Written for this language only: the others do not take it.
        Assert.Equal(
            [.. Languages.Select(l => $"{l}|{(l == "xd" ? 1 : 0)}")],
            await world.RowsAsync("SELECT Language, IIF(Name = N'Is open xd', 1, 0) FROM rpt.v_StateName WHERE Kind = N'Period' AND Value = 1 ORDER BY Language"));

        // The kinds have texts, not only their codes: English, Russian and Kazakh differ, and xd takes the English one.
        Assert.Equal(["3"], await world.RowsAsync("SELECT COUNT(DISTINCT Name) FROM rpt.v_StateName WHERE Kind = N'RowKind' AND Code = N'Total'"));
        Assert.Equal(["3"], await world.RowsAsync("SELECT COUNT(DISTINCT Name) FROM rpt.v_StateName WHERE Kind = N'ColumnKind' AND Code = N'YearOfMonths'"));
    }

    /// <summary>A row with 3 and 4 in its months, 7 their sum, 14 made of that sum, and 2 and 5 of no month; the report adds the months only.</summary>
    [Fact]
    public async Task Months_are_told_from_what_is_added_up_from_them()
    {
        foreach (var template in new[] { "TNA", "TNB" })
        {
            Assert.Equal(
                [
                    "FUEL||Common|", "FUEL_Name_en||Common|", "P1||Common|2", "P2||Common|5", "Q||YearOfMonths|7", "U||Common|",
                    "W_M01|1|Month|3", "W_M02|2|Month|4", "Y||YearOfMonths|14",
                ],
                await world.RowsAsync($"""
                    SELECT ColumnCode, ColumnMonth, ColumnKind, CAST(ValueNumeric AS int) FROM rpt.v_DocumentCells
                     WHERE TemplateCode = N'{template}' AND RowKey = N'R1' AND SheetCopyOrdinal = 1 AND ProjectCode = N'P1{template}' ORDER BY ColumnCode
                    """));
            Assert.Equal(
                ["1|3", "2|4"],
                await world.RowsAsync($"""
                    SELECT ColumnMonth, CAST(SUM(ValueNumeric) AS int) FROM rpt.v_DocumentCells
                     WHERE TemplateCode = N'{template}' AND RowKey = N'R1' AND SheetCopyOrdinal = 1 AND ProjectCode = N'P1{template}' AND ColumnKind = N'Month'
                     GROUP BY ColumnMonth ORDER BY ColumnMonth
                    """));
        }
    }

    /// <summary>
    /// A record named only in one language shows that name there and the default name or its code elsewhere, never nothing; the numbers and the
    /// count of rows are what they were.
    /// </summary>
    [Fact]
    public async Task A_table_view_names_its_records_units_and_sheet_in_every_language()
    {
        foreach (var view in Views)
        {
            Assert.Equal(
                ["R1|Diesel ru|DSL|DSL", "R2|Gas en|Gas en|Gas xd"],
                await world.RowsAsync($"SELECT DISTINCT _RowKey, FUEL_Name_ru, FUEL_Name_kz, FUEL_Name_xd FROM rpt.{view} ORDER BY _RowKey"));
            Assert.Equal(
                ["Unit en|Unit ru|Unit en"], await world.RowsAsync($"SELECT DISTINCT U_Name_en, U_Name_ru, U_Name_xd FROM rpt.{view}"));
            Assert.Equal(["8|56"], await world.RowsAsync($"SELECT COUNT(*), CAST(SUM(Q) AS int) FROM rpt.{view}"));
        }
    }

    /// <summary>
    /// The document renamed the sheet in one language only: that language gives the name of the document, the others that of the template, and
    /// the copy is called as its original.
    /// </summary>
    [Fact]
    public async Task A_sheet_has_the_name_the_document_gave_it_and_the_template_name_elsewhere()
    {
        string[] both = ["1|Sheet's en|Own kz|Sheet ru|Sheet's en", "2|Sheet's en|Own kz|Sheet ru|Sheet's en"];
        foreach (var view in Views)
        {
            Assert.Equal(
                both,
                await world.RowsAsync($"""
                    SELECT DISTINCT _SheetCopyOrdinal, _SheetName_en, _SheetName_kz, _SheetName_ru, _SheetName_xd FROM rpt.{view} ORDER BY _SheetCopyOrdinal
                    """));
        }

        Assert.Equal(
            [.. both.Select(line => line[..line.LastIndexOf('|')])],
            await world.RowsAsync("""
                SELECT DISTINCT SheetCopyOrdinal, JSON_VALUE(SheetNameL10n, N'$.en'), JSON_VALUE(SheetNameL10n, N'$.kz'), JSON_VALUE(SheetNameL10n, N'$.ru')
                  FROM rpt.v_DocumentCells ORDER BY SheetCopyOrdinal
                """));
    }

    /// <summary>A column of the template that already has the name of a new column stays what it is, in its place, with its own value.</summary>
    [Fact]
    public async Task A_column_of_the_template_keeps_its_name_place_and_value()
    {
        foreach (var view in Views)
        {
            var columns = await world.ColumnsAsync(view);
            Assert.Equal(["FUEL", "FUEL_Name_en", "U", "W_M01"], columns.SkipWhile(c => c != "FUEL").Take(4));
            Assert.Single(columns, c => c == "FUEL_Name_en");
            Assert.Equal(
                [
                    "_SheetName_en", "_SheetName_ru", "_SheetName_kz", "_SheetName_xd", "FUEL_Name_ru", "FUEL_Name_kz", "FUEL_Name_xd",
                    "U_Name_en", "U_Name_ru", "U_Name_kz", "U_Name_xd",
                ],
                columns.TakeLast(11));
            Assert.Equal(["typed"], await world.RowsAsync($"SELECT DISTINCT FUEL_Name_en FROM rpt.{view}"));
        }
    }

    /// <summary>Two projects work on one version: joined by version, column and one language, the names double nothing.</summary>
    [Fact]
    public async Task The_names_of_columns_joined_to_the_cells_double_no_sum()
    {
        const string join = """
              FROM rpt.v_DocumentCells AS c
              JOIN rpt.v_ColumnName AS n ON n.TemplateCode = c.TemplateCode AND n.TemplateVersion = c.TemplateVersion AND n.SheetCode = c.SheetCode
                                        AND n.TableCode = c.TableCode AND n.ColumnCode = c.ColumnCode
             WHERE c.TemplateCode = N'TNA' AND c.ColumnCode = N'W_M01'
            """;
        Assert.Equal(["8|24"], await world.RowsAsync($"SELECT COUNT(*), CAST(SUM(c.ValueNumeric) AS int) {join} AND n.Language = 'ru'"));
        foreach (var (language, header) in new[] { ("en", "Water en"), ("ru", "Water ru"), ("kz", "Water en"), ("xd", "Water xd") })
        {
            Assert.Equal(
                [$"Sheet{(language == "ru" ? " ru" : "'s en")}|Table en|{header}|1|W|Month|"],
                await world.RowsAsync($"SELECT DISTINCT n.SheetName, n.TableName, n.Header, n.MonthNumber, n.MonthViewColumn, n.ColumnKind, n.RegistryName {join} AND n.Language = '{language}'"));
        }

        // The name of the column in the view of months is one a report can ask that view for.
        Assert.Contains("W", await world.ColumnsAsync("v_TNA_S_A_m"));
        Assert.Equal(
            ["en|FTNA|FTNA", "ru|FTNA|Fuels ru"],
            await world.RowsAsync("SELECT Language, RegistryCode, RegistryName FROM rpt.v_ColumnName WHERE TemplateCode = N'TNA' AND ColumnCode = N'FUEL' AND Language IN ('en', 'ru') ORDER BY Language"));
    }

    [Fact]
    public async Task Records_and_units_are_named_one_row_for_each_language()
    {
        Assert.Equal(
            ["DSL|en|DSL", "DSL|kz|DSL", "DSL|ru|Diesel ru", "DSL|xd|DSL", "GAS|en|Gas en", "GAS|kz|Gas en", "GAS|ru|Gas en", "GAS|xd|Gas xd"],
            await world.RowsAsync("""
                SELECT e.Code, n.Language, n.Name FROM rpt.v_RegistryEntryName AS n JOIN dic.RegistryEntry AS e ON e.Id = n.Id
                  JOIN cfg.RegistryDef AS r ON r.Id = e.RegistryDefId WHERE r.Code = N'FTNA' ORDER BY e.Code, n.Language
                """));
        Assert.Equal(
            ["en|Unit en", "kz|Unit en", "ru|Unit ru", "xd|Unit en"],
            await world.RowsAsync("SELECT n.Language, n.Name FROM rpt.v_UnitName AS n JOIN uom.Unit AS u ON u.Id = n.Id WHERE u.Code = N'f170u' ORDER BY n.Language"));
    }

    [Fact]
    public async Task A_registry_view_and_a_header_view_name_their_records_behind_all_other_columns()
    {
        Assert.Equal(
            ["DSL|DSL|Diesel ru|DSL|Kind en|Kind kz", "GAS|Gas en|Gas en|Gas xd||"],
            await world.RowsAsync("SELECT _EntryCode, _Name_en, _Name_ru, _Name_xd, KIND_Name_ru, KIND_Name_kz FROM rpt.reg_FTNA ORDER BY _EntryCode"));
        Assert.Equal(
            ["_ProjectCode", "_Name_en", "_Name_ru", "_Name_kz", "_Name_xd", "KIND_Name_en", "KIND_Name_ru", "KIND_Name_kz", "KIND_Name_xd"],
            (await world.ColumnsAsync("reg_FTNA")).TakeLast(9));

        Assert.Equal(
            ["PLACE_Name_en", "PLACE_Name_ru", "PLACE_Name_kz", "PLACE_Name_xd"], (await world.ColumnsAsync("hdr_TNA")).TakeLast(4));
        Assert.Equal(
            ["Diesel ru|DSL"], await world.RowsAsync("SELECT PLACE_Name_ru, PLACE_Name_xd FROM rpt.hdr_TNA WHERE PLACE IS NOT NULL"));
    }

    /// <summary>A data set that is filled by names must not take a name for a value: the new columns stand beside the link as its companions.</summary>
    [Fact]
    public async Task The_name_columns_are_companions_of_their_link()
    {
        Assert.Equal(
            ["FUEL|0", "FUEL_Id|1", "FUEL_Name_kz|1", "FUEL_Name_ru|1", "FUEL_Name_xd|1"],
            await world.RowsAsync("""
                SELECT Name, IsCompanion FROM rpt.fn_DatasetViewColumns(OBJECT_ID(N'rpt.v_TNA_S_A'), 0)
                 WHERE Name LIKE N'FUEL%' AND Name <> N'FUEL_Name_en' ORDER BY Name
                """));
    }

    /// <summary>
    /// More links than a view can name in all languages: the view is still made, with every month and every value, and the names that found no
    /// room are told of.
    /// </summary>
    [Fact]
    public async Task A_table_with_too_many_links_loses_names_and_not_values()
    {
        var columns = await world.ColumnsAsync("v_TNW_S_A");
        Assert.Equal(200, columns.Count(c => c.StartsWith('L') && !c.Contains('_', StringComparison.Ordinal)));
        Assert.Equal(12, columns.Count(c => c.StartsWith("W_M", StringComparison.Ordinal)));
        Assert.InRange(columns.Count(c => c.Contains("_Name_", StringComparison.Ordinal)), 1, 799);
        Assert.InRange(columns.Count, 1, 1024);
        Assert.Contains("W", await world.ColumnsAsync("v_TNW_S_A_m"));
        Assert.Contains("v_TNW_S_A", world.Warnings, StringComparison.Ordinal);
    }

    /// <summary>A registry with more links than a view can name in all languages: the view is made with every field, and says which names it left out.</summary>
    [Fact]
    public async Task A_registry_with_too_many_links_loses_names_and_not_fields()
    {
        await world.ExecuteAsync($$"""
            INSERT INTO cfg.RegistryDef (Code, NameL10n) VALUES (N'FWIDE', N'{}');
            DECLARE @reg int = SCOPE_IDENTITY();
            INSERT INTO cfg.RegistryFieldDef (RegistryDefId, Code, NameL10n, DataType, Ordinal, RefRegistryDefId)
            SELECT TOP (200) @reg, CONCAT(N'L', x.No), N'{}', {{(int)CellDataType.Lookup}}, x.No, @reg
              FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS No FROM sys.all_columns) AS x ORDER BY x.No;
            """);

        var said = Assert.Single(await world.RowsAsync("EXEC rpt.usp_GenerateRegistryViews @RegistryCode = N'FWIDE'"));

        var columns = await world.ColumnsAsync("reg_FWIDE");
        Assert.Equal(200, columns.Count(c => c.StartsWith('L') && !c.Contains('_', StringComparison.Ordinal)));
        Assert.Equal(1024, columns.Count);
        Assert.StartsWith("reg_FWIDE|Created|", said, StringComparison.Ordinal);
        var leftOut = LinkNames(said);
        Assert.NotEmpty(leftOut);
        Assert.Empty(leftOut.Intersect(columns));
    }

    /// <summary>The generator of the views of one version tells of the names it left out, by name.</summary>
    [Fact]
    public async Task The_views_of_a_version_tell_which_names_they_left_out()
    {
        await world.ExecuteAsync($$"""
            DECLARE @t datetime2 = '2026-01-10', @v int, @a int, @reg int = (SELECT Id FROM cfg.RegistryDef WHERE Code = N'FTNA');
            INSERT INTO cfg.Template (Code, NameL10n, CreatedAt, CreatedByUserId) VALUES (N'TNV', N'{}', @t, 1);
            INSERT INTO cfg.TemplateVersion (TemplateId, Version, Status, CreatedAt, CreatedByUserId) VALUES (SCOPE_IDENTITY(), N'1', 0, @t, 1);
            SET @v = SCOPE_IDENTITY();
            INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal) VALUES (@v, N'S', N'{}', 1);
            INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode) VALUES (SCOPE_IDENTITY(), N'A', N'{}', 1, 0, 0);
            SET @a = SCOPE_IDENTITY();
            INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType, LookupRegistryDefId)
            SELECT TOP (215) @a, CONCAT(N'L', x.No), N'{}', x.No, {{(int)CellDataType.Lookup}}, @reg
              FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS No FROM sys.all_columns) AS x ORDER BY x.No;
            UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = @t, PublishedByUserId = 1 WHERE Id = @v;
            """);

        var said = await world.RowsAsync("""
            DECLARE @v int = (SELECT v.Id FROM cfg.TemplateVersion AS v JOIN cfg.Template AS t ON t.Id = v.TemplateId WHERE t.Code = N'TNV');
            EXEC rpt.usp_GenerateTemplateViews @TemplateVersionId = @v, @MonthRouting = 0;
            """);

        var row = Assert.Single(said).Split('|');
        var leftOut = LinkNames(row[3]);
        Assert.NotEmpty(leftOut);
        Assert.Empty(leftOut.Intersect(await world.ColumnsAsync(row[1]["rpt.".Length..])));

        var version = int.Parse(Assert.Single(await world.RowsAsync("SELECT v.Id FROM cfg.TemplateVersion AS v JOIN cfg.Template AS t ON t.Id = v.TemplateId WHERE t.Code = N'TNV'")), CultureInfo.InvariantCulture);
        Assert.Contains(await world.LogOfGenerationAsync(version), line => line.Contains(row[1], StringComparison.Ordinal) && LinkNames(line).Contains(leftOut[0]));
    }

    /// <summary>The names of links in the text of a warning; the last one may be cut.</summary>
    private static List<string> LinkNames(string warning) => [.. Regex.Matches(warning, "L[0-9]+_Name_[a-z]+").Select(m => m.Value)];

    /// <summary>A name that is no JSON, written past the application: that record shows its code, the others keep their names.</summary>
    [Fact]
    public async Task A_name_that_is_no_json_costs_one_name_and_not_the_view()
    {
        var names = """
            SELECT e.Code, n.Name FROM rpt.v_RegistryEntryName AS n JOIN dic.RegistryEntry AS e ON e.Id = n.Id JOIN cfg.RegistryDef AS d ON d.Id = e.RegistryDefId
             WHERE d.Code = N'FTNA' AND n.Language = N'en' ORDER BY e.Code
            """;
        var before = await world.RowsAsync(names);
        await world.ExecuteAsync("""
            UPDATE e SET DisplayL10n = N'no json' FROM dic.RegistryEntry AS e JOIN cfg.RegistryDef AS d ON d.Id = e.RegistryDefId WHERE d.Code = N'FTNA' AND e.Code = N'DSL';
            UPDATE s SET NameOverrideL10n = N'no json' FROM doc.DocumentSheet AS s JOIN doc.Document AS d ON d.Id = s.DocumentId WHERE d.BusinessKey = N'D1TNA' AND s.CopyOfId IS NULL;
            """);
        try
        {
            Assert.Equal(["DSL|DSL", "GAS|Gas en"], await world.RowsAsync(names));
            Assert.Equal(["DSL|DSL", "GAS|Gas en"], await world.RowsAsync("SELECT _EntryCode, _Name_en FROM rpt.reg_FTNA ORDER BY _EntryCode"));
            Assert.Equal(["DSL", "Gas en"], await world.RowsAsync("SELECT DISTINCT FUEL_Name_ru FROM rpt.v_TNA_S_A ORDER BY FUEL_Name_ru"));
            Assert.Equal(
                ["D1TNA|{\"en\":\"Sheet's en\",\"ru\":\"Sheet ru\"}", "D2TNA|{\"en\":\"Sheet's en\",\"kz\":\"Own kz\",\"ru\":\"Sheet ru\"}"],
                await world.RowsAsync("""
                    SELECT d.BusinessKey, o.Names FROM rpt.fn_OwnSheetNames() AS o JOIN doc.Document AS d ON d.Id = o.DocumentId
                     WHERE d.BusinessKey LIKE N'D_TNA' ORDER BY d.BusinessKey
                    """));
            // A document whose own names are lost shows those of the template, in every language, and all its rows.
            foreach (var view in Views.Where(v => v.StartsWith("v_TNA", StringComparison.Ordinal)))
            {
                Assert.Equal(
                    ["1|Sheet's en|Sheet's en|Sheet ru|Sheet's en 1|14", "2|Sheet's en|Sheet's en|Sheet ru|Sheet's en 2|14"],
                    await world.RowsAsync($"""
                        SELECT _SheetCopyOrdinal, _SheetName_en, _SheetName_kz, _SheetName_ru, _SheetDisplayName, CAST(SUM(Q) AS int) FROM rpt.{view} WHERE _ProjectCode = N'P1TNA'
                         GROUP BY _SheetCopyOrdinal, _SheetName_en, _SheetName_kz, _SheetName_ru, _SheetDisplayName ORDER BY _SheetCopyOrdinal
                        """));
            }

            Assert.Equal(
                ["Sheet's en 1|14", "Sheet's en 2|14"],
                await world.RowsAsync("""
                    SELECT SheetDisplayName, CAST(SUM(ValueNumeric) AS int) FROM rpt.v_DocumentCells WHERE ProjectCode = N'P1TNA' AND ColumnCode = N'Q'
                     GROUP BY SheetDisplayName ORDER BY SheetDisplayName
                    """));
        }
        finally
        {
            await world.ExecuteAsync("""
                UPDATE e SET DisplayL10n = N'{"ru":"Diesel ru"}' FROM dic.RegistryEntry AS e JOIN cfg.RegistryDef AS d ON d.Id = e.RegistryDefId WHERE d.Code = N'FTNA' AND e.Code = N'DSL';
                UPDATE s SET NameOverrideL10n = N'{"kz":"Own kz"}' FROM doc.DocumentSheet AS s JOIN doc.Document AS d ON d.Id = s.DocumentId WHERE d.BusinessKey = N'D1TNA' AND s.CopyOfId IS NULL;
                """);
        }

        Assert.Equal(before, await world.RowsAsync(names));
    }

    /// <summary>The same in the texts of the template: the sheet is called by its code, the row of the broken label has no name, and the views are made.</summary>
    /// <remarks>All in one transaction that is given up: a published template cannot be repaired, and the other tests read every document of this database.</remarks>
    [Fact]
    public async Task A_sheet_or_a_label_of_the_template_that_is_no_json_costs_one_name_and_not_the_views()
    {
        var rows = await world.RowsAsync($$"""
            SET NOCOUNT ON;
            BEGIN TRANSACTION;
            DECLARE @t datetime2 = '2026-01-10', @v int, @s int, @a int, @p int, @d bigint;
            INSERT INTO cfg.Template (Code, NameL10n, CreatedAt, CreatedByUserId) VALUES (N'TNJ', N'{}', @t, 1);
            INSERT INTO cfg.TemplateVersion (TemplateId, Version, Status, CreatedAt, CreatedByUserId) VALUES (SCOPE_IDENTITY(), N'1', 0, @t, 1);
            SET @v = SCOPE_IDENTITY();
            INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal) VALUES (@v, N'S', N'no json', 1);
            SET @s = SCOPE_IDENTITY();
            INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode) VALUES (@s, N'A', N'{}', 1, 0, 0);
            SET @a = SCOPE_IDENTITY();
            INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType) VALUES (@a, N'N', N'{}', 1, {{(int)CellDataType.Decimal}});
            INSERT INTO cfg.RowDef (TableDefId, RowKey, Ordinal, LabelL10n, RowKind)
            VALUES (@a, N'R1', 1, N'{"en":"Row en"}', {{(int)RowKind.Item}}), (@a, N'R2', 2, N'no json', {{(int)RowKind.Item}});
            UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = @t, PublishedByUserId = 1 WHERE Id = @v;
            INSERT INTO doc.Project (Code, NameL10n, PeriodStart, PeriodEnd, TemplateVersionId, PeriodKind, PeriodPolicyId, TimeZoneId, Status)
            VALUES (N'PTNJ', N'{}', '20260101', '20261231', @v, 0, (SELECT MIN(Id) FROM doc.PeriodPolicy), N'Asia/Atyrau', 1);
            SET @p = SCOPE_IDENTITY();
            INSERT INTO doc.Period (ProjectId, PeriodKey, Sequence, PeriodStart, PeriodEnd, State, ComputedOpenAt, ComputedGraceAt, ComputedCloseAt, StateChangedAt)
            VALUES (@p, 202601, 1, '20260101', '20260131', 0, @t, @t, @t, @t);
            INSERT INTO doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId) VALUES (@p, N'DTNJ', @t, 1, @t, 1);
            SET @d = SCOPE_IDENTITY();
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt) VALUES (202601, NEXT VALUE FOR doc.TableInstanceSeq, @d, @a, @t, @t);
            INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, ModifiedAt)
            SELECT 202601, NEXT VALUE FOR doc.TableRowSeq, ti.Id, rd.RowKey, rd.Id, rd.Ordinal, @t FROM doc.TableInstance AS ti JOIN cfg.RowDef AS rd ON rd.TableDefId = @a WHERE ti.DocumentId = @d;
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsEmpty)
            SELECT 202601, r.Id, c.Id, @a, r.Ordinal, 0 FROM doc.TableRow AS r JOIN doc.TableInstance AS ti ON ti.Id = r.TableInstanceId JOIN cfg.ColumnDef AS c ON c.TableDefId = @a WHERE ti.DocumentId = @d;
            EXEC rpt.usp_GenerateTemplateViews @TemplateVersionId = @v, @MonthRouting = 0;
            EXEC rpt.usp_GenerateStableViews @TemplateVersionId = @v, @MonthRouting = 0;
            SELECT N'version', _RowKey, _RowName_en, _SheetName_en, _SheetDisplayName, CAST(N AS int) FROM rpt.v_TNJ_S_A_v1
            UNION ALL
            SELECT N'stable', _RowKey, _RowName_en, _SheetName_en, _SheetDisplayName, CAST(N AS int) FROM rpt.v_TNJ_S_A
            UNION ALL
            SELECT N'cells', RowKey, NULL, NULL, SheetDisplayName, CAST(ValueNumeric AS int) FROM rpt.v_DocumentCells WHERE ProjectCode = N'PTNJ'
             ORDER BY 1, 2;
            ROLLBACK TRANSACTION;
            """);

        Assert.Equal(
            [
                "cells|R1|||S|1", "cells|R2|||S|2", "stable|R1|Row en|S|S|1", "stable|R2||S|S|2", "version|R1|Row en|S|S|1", "version|R2||S|S|2",
            ],
            rows.Where(line => !line.Contains("|Created|", StringComparison.Ordinal)));
    }

    /// <summary>What is written past the application, and the rows a view gives then: every other name, and nothing where the broken one stands.</summary>
    private static readonly Dictionary<string, (string Text, string[] Rows)> BrokenNames = new(StringComparer.Ordinal)
    {
        ["v_RegistryEntry"] = ("""
            UPDATE e SET DisplayL10n = N'no json' FROM dic.RegistryEntry AS e JOIN cfg.RegistryDef AS d ON d.Id = e.RegistryDefId WHERE d.Code = N'FTNA' AND e.Code = N'DSL';
            SELECT EntryCode, Name_en, CONCAT(Name_ru, Name_kz) FROM rpt.v_RegistryEntry WHERE RegistryCode = N'FTNA' AND EntryCode = N'DSL'
            UNION ALL
            SELECT EntryCode, Name_en, N'' FROM rpt.v_RegistryEntry WHERE RegistryCode = N'FTNA' AND EntryCode = N'GAS' ORDER BY EntryCode;
            """, ["DSL||", "GAS|Gas en|"]),
        ["v_Unit"] = ("""
            INSERT INTO uom.Unit (Code, SymbolL10n, NameL10n, DimensionId, FactorToBase, OffsetToBase, IsBase)
            SELECT n.Code, n.Symbol, n.Name, u.DimensionId, 5, 0, 0 FROM uom.Unit AS u
             CROSS JOIN (VALUES (N'f248a', N'no json', N'{"en":"Unit a"}'), (N'f248b', N'{"en":"b"}', N'no json'), (N'f248c', N'{"en":"c"}', N'{"en":"Unit c"}')) AS n (Code, Symbol, Name)
             WHERE u.Code = N'f170u';
            SELECT UnitCode, Symbol_en, Name_en, CONCAT(Symbol_ru, Symbol_kz, Name_ru, Name_kz) FROM rpt.v_Unit WHERE UnitCode LIKE N'f248_' ORDER BY UnitCode;
            """, ["f248a||Unit a|", "f248b|b||", "f248c|c|Unit c|"]),
        ["v_TemplateColumn"] = ("""
            DECLARE @v int;
            INSERT INTO cfg.Template (Code, NameL10n, CreatedAt, CreatedByUserId) VALUES (N'TNV', N'{}', '2026-01-10', 1);
            INSERT INTO cfg.TemplateVersion (TemplateId, Version, Status, CreatedAt, CreatedByUserId) VALUES (SCOPE_IDENTITY(), N'1', 0, '2026-01-10', 1);
            SET @v = SCOPE_IDENTITY();
            INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal) VALUES (@v, N'S', N'no json', 1);
            INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode) VALUES (SCOPE_IDENTITY(), N'A', N'{}', 1, 0, 0);
            INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType) VALUES (SCOPE_IDENTITY(), N'N1', N'{"en":"One en"}', 1, 1);
            INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal) VALUES (@v, N'S2', N'{"en":"Sheet en"}', 2);
            INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode) VALUES (SCOPE_IDENTITY(), N'A', N'{}', 1, 0, 0);
            INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType) VALUES (SCOPE_IDENTITY(), N'N2', N'no json', 1, 1);
            UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = '2026-01-10', PublishedByUserId = 1 WHERE Id = @v;
            SELECT ColumnCode, SheetName_en, Header_en, CONCAT(SheetName_ru, SheetName_kz, Header_ru, Header_kz) FROM rpt.v_TemplateColumn WHERE TemplateCode = N'TNV' ORDER BY ColumnCode;
            """, ["N1||One en|", "N2|Sheet en||"]),
        ["v_Project"] = ("""
            UPDATE doc.Project SET NameL10n = CASE Code WHEN N'P1TNA' THEN N'no json' ELSE N'{"en":"Two en"}' END WHERE Code IN (N'P1TNA', N'P2TNA');
            SELECT ProjectCode, Name_en, CONCAT(Name_ru, Name_kz) FROM rpt.v_Project WHERE ProjectCode IN (N'P1TNA', N'P2TNA') ORDER BY ProjectCode;
            """, ["P1TNA||", "P2TNA|Two en|"]),
        ["v_Document"] = ("""
            UPDATE doc.Document SET NameL10n = CASE BusinessKey WHEN N'D1TNA' THEN N'no json' ELSE N'{"en":"Two en"}' END WHERE BusinessKey IN (N'D1TNA', N'D2TNA');
            SELECT DocumentKey, Name_en, CONCAT(Name_ru, Name_kz) FROM rpt.v_Document WHERE DocumentKey IN (N'D1TNA', N'D2TNA') ORDER BY DocumentKey;
            """, ["D1TNA||", "D2TNA|Two en|"]),
        ["v_MethodologyVersion"] = ("""
            INSERT INTO calc.Methodology (Code, NameL10n) VALUES (N'F248_1', N'no json'), (N'F248_2', N'{"en":"Two en"}');
            INSERT INTO calc.MethodologyVersion (MethodologyId, Version, Level, Status, CreatedAt, CreatedByUserId)
            SELECT Id, N'1', 1, 0, '2026-01-10', 1 FROM calc.Methodology WHERE Code LIKE N'F248[_]_';
            SELECT MethodologyCode, Name_en, CONCAT(Name_ru, Name_kz) FROM rpt.v_MethodologyVersion WHERE MethodologyCode LIKE N'F248[_]_' ORDER BY MethodologyCode;
            """, ["F248_1||", "F248_2|Two en|"]),
        ["v_DatasetColumn"] = ("""
            DECLARE @r int;
            INSERT INTO cfg.ReportDataset (Code, NameL10n, IsActive) VALUES (N'f248', N'{}', 1);
            INSERT INTO cfg.ReportDatasetRevision (DatasetId, Revision, Status) VALUES (SCOPE_IDENTITY(), 1, 0);
            SET @r = SCOPE_IDENTITY();
            INSERT INTO cfg.ReportDatasetColumn (RevisionId, Code, Kind, NameL10n, Ordinal) VALUES (@r, N'C1', 1, N'no json', 1), (@r, N'C2', 1, N'{"en":"Two en"}', 2);
            INSERT INTO sec.[User] (UserName, DisplayName, Provider, PasswordHash, SecurityStamp, CreatedAt) VALUES (N'f248', N'f248', 1, N'not-a-real-hash', N'x', '2026-01-10');
            UPDATE cfg.ReportDatasetRevision SET Status = 1, PublishedAt = '2026-01-10', PublishedByUserId = SCOPE_IDENTITY(), PublishReason = N'test' WHERE Id = @r;
            SELECT ColumnCode, NameEn, CONCAT(NameRu, NameKz) FROM rpt.v_DatasetColumn WHERE DatasetCode = N'f248' ORDER BY ColumnCode;
            """, ["C1||", "C2|Two en|"]),
    };

    /// <summary>F248: the views of codes and names give every row, too, when a name is no JSON; the code stands beside the empty name.</summary>
    /// <remarks>In a transaction that is given up. Mutation: take the question <c>ISJSON</c> out of a view - its case is red (13609).</remarks>
    [Theory]
    [Trait("Finding", "F248")]
    [InlineData("v_RegistryEntry")]
    [InlineData("v_Unit")]
    [InlineData("v_TemplateColumn")]
    [InlineData("v_Project")]
    [InlineData("v_Document")]
    [InlineData("v_MethodologyVersion")]
    [InlineData("v_DatasetColumn")]
    public async Task A_name_that_is_no_json_costs_one_name_of_a_view_of_codes(string view)
    {
        var (text, rows) = BrokenNames[view];

        Assert.Equal(rows, await world.RowsAsync($"SET NOCOUNT ON; BEGIN TRANSACTION; {text} ROLLBACK TRANSACTION;"));
    }

    /// <summary>
    /// One table is too wide for a view: the error tells of it, and what the views of the other tables had to leave out is in the log all the same, for the
    /// views of the version and for the stable ones.
    /// </summary>
    [Fact]
    public async Task What_the_other_tables_left_out_is_told_although_one_table_fails()
    {
        var version = int.Parse(Assert.Single(await world.RowsAsync($$"""
            SET NOCOUNT ON;
            DECLARE @t datetime2 = '2026-01-10', @v int, @s int, @a int, @b int, @reg int = (SELECT Id FROM cfg.RegistryDef WHERE Code = N'FTNA');
            INSERT INTO cfg.Template (Code, NameL10n, CreatedAt, CreatedByUserId) VALUES (N'TNX', N'{}', @t, 1);
            INSERT INTO cfg.TemplateVersion (TemplateId, Version, Status, CreatedAt, CreatedByUserId) VALUES (SCOPE_IDENTITY(), N'1', 0, @t, 1);
            SET @v = SCOPE_IDENTITY();
            INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal) VALUES (@v, N'S', N'{}', 1);
            SET @s = SCOPE_IDENTITY();
            INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode) VALUES (@s, N'A', N'{}', 1, 0, 0);
            SET @a = SCOPE_IDENTITY();
            INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode) VALUES (@s, N'B', N'{}', 2, 0, 0);
            SET @b = SCOPE_IDENTITY();
            WITH x AS (SELECT TOP (1001) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS No FROM sys.all_columns)
            INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType, LookupRegistryDefId)
            SELECT @a, CONCAT(N'L', x.No), N'{}', x.No, {{(int)CellDataType.Lookup}}, @reg FROM x WHERE x.No <= 215
            UNION ALL
            SELECT @b, CONCAT(N'H', x.No), N'{}', x.No, {{(int)CellDataType.Decimal}}, NULL FROM x;
            UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = @t, PublishedByUserId = 1 WHERE Id = @v;
            SELECT @v;
            """)), CultureInfo.InvariantCulture);
        try
        {
            var (log, error) = await world.FailedGenerationAsync(version);

            Assert.Equal(50422, error.Number);
            foreach (var view in new[] { "v_TNX_S_A_v1", "v_TNX_S_A" })
            {
                var line = Assert.Single(log, l => Regex.IsMatch(l, view + "(?![A-Za-z0-9_])") && LinkNames(l).Count > 0);
                Assert.Empty(LinkNames(line).Intersect(await world.ColumnsAsync(view)));
                Assert.NotEmpty(await world.ColumnsAsync(view));
            }
        }
        finally
        {
            // Not published any more: the runs over all templates in the other tests would fail at the wide table.
            await world.ExecuteAsync($"UPDATE cfg.TemplateVersion SET Status = 0, PublishedAt = NULL, PublishedByUserId = NULL WHERE Id = {version}");
        }
    }

    /// <summary>
    /// A report that asks for the earlier columns only does not read what the new ones need, and the names cost the same for each row at any size.
    /// </summary>
    /// <remarks>
    /// What is measured is the rows the server reads, not the pages: a name looked up by reading a whole table for every row grows with the square
    /// while its few pages do not show it.
    /// </remarks>
    [Theory]
    [InlineData("rpt.v_{0}_S_A", "_RowKey, FUEL, W_M01, Q, _SheetDisplayName", "_SheetName_ru, _SheetName_xd, FUEL_Name_ru, FUEL_Name_xd, U_Name_ru", "RegistryEntry,Unit")]
    [InlineData("(SELECT * FROM rpt.v_DocumentCells WHERE TemplateCode = N'{0}') AS c", "RowKey, ColumnCode, ValueNumeric, SheetDisplayName, RowNameL10n", "SheetNameL10n, ColumnMonth, ColumnKind", "FormulaDef,FormulaDependency")]
    public async Task The_price_grows_in_a_straight_line_and_the_earlier_columns_do_not_pay(string source, string earlier, string named, string needed)
    {
        (long Rows, long Read)? smaller = null;
        foreach (var size in new[] { 6, 300, 1000 })
        {
            var from = string.Format(CultureInfo.InvariantCulture, source, $"TNP{size}");
            var (rows, _, tables) = await world.CostAsync($"SELECT COUNT(*), SUM(CAST(CHECKSUM({earlier}) AS bigint)) FROM {from}");
            Assert.True(rows >= size, $"{rows} rows of a table of {size}");
            Assert.Contains("CellValue", tables);
            Assert.Empty(tables.Intersect(needed.Split(','), StringComparer.Ordinal));

            var (same, read, _) = await world.CostAsync($"SELECT COUNT(*), SUM(CAST(CHECKSUM({named}) AS bigint)) FROM {from}");
            Assert.Equal(rows, same);
            Assert.True(read > rows, $"{rows} rows: {read} rows read");
            if (smaller is { } less)
            {
                Assert.True(read - less.Read <= 100 * (rows - less.Rows), $"{less.Rows} rows: {less.Read} rows read, {rows} rows: {read}");
            }

            smaller = (rows, read);
        }
    }

    /// <summary>
    /// A language added later: every view made again gets it at the end, nothing else moves, and it is the languages that make the views stale. The
    /// administrator chooses the code; one with an underscore is a language like the others.
    /// </summary>
    [Theory]
    [InlineData("aa")]
    [InlineData("pt_BR")]
    public async Task A_language_added_later_comes_last(string language)
    {
        var before = await world.ColumnsAsync("v_TNA_S_A");
        await world.ExecuteAsync($"INSERT INTO sys_ecr.Language (Code, NameNative, Ordinal, IsDefault, IsActive) VALUES (N'{language}', N'First', 0, 0, 1)");
        try
        {
            await world.ExecuteAsync("EXEC rpt.usp_GenerateStableViews @MonthRouting = 0, @OnlyIfChanged = 1");
            Assert.Equal([.. before, $"_SheetName_{language}", $"FUEL_Name_{language}", $"U_Name_{language}"], await world.ColumnsAsync("v_TNA_S_A"));

            await world.ExecuteAsync("EXEC rpt.usp_GenerateRegistryViews @RegistryCode = N'FTNA'; EXEC rpt.usp_GenerateHeaderViews;");
            Assert.Contains($"_Name_{language}", await world.ColumnsAsync("reg_FTNA"));
            Assert.Contains($"PLACE_Name_{language}", await world.ColumnsAsync("hdr_TNA"));
        }
        finally
        {
            await world.ExecuteAsync($"""
                DELETE FROM sys_ecr.Language WHERE Code = N'{language}'; EXEC rpt.usp_GenerateStableViews @MonthRouting = 0;
                EXEC rpt.usp_GenerateRegistryViews @RegistryCode = N'FTNA'; EXEC rpt.usp_GenerateHeaderViews;
                """);
        }

        Assert.Equal(before, await world.ColumnsAsync("v_TNA_S_A"));
    }

    /// <summary>
    /// The code beside a link and the unit beside a number keep their names in a registry view and in a header view: with the languages code and
    /// unitid the names of A and B would be A_Name_code and B_Name_unitid, and A_Name has its A_Name_Code, B_Name its B_Name_UnitId.
    /// </summary>
    [Fact]
    public async Task The_code_and_the_unit_beside_a_field_keep_their_names()
    {
        await world.ExecuteAsync($$"""
            DECLARE @t datetime2 = '2026-01-10', @v int, @reg int;
            INSERT INTO cfg.RegistryDef (Code, NameL10n) VALUES (N'FCODE', N'{}');
            SET @reg = SCOPE_IDENTITY();
            INSERT INTO cfg.RegistryFieldDef (RegistryDefId, Code, NameL10n, DataType, Ordinal, RefRegistryDefId)
            VALUES (@reg, N'A', N'{}', {{(int)CellDataType.Lookup}}, 1, @reg), (@reg, N'A_Name', N'{}', {{(int)CellDataType.Lookup}}, 2, @reg),
                   (@reg, N'B', N'{}', {{(int)CellDataType.Lookup}}, 3, @reg), (@reg, N'B_Name', N'{}', {{(int)CellDataType.Unit}}, 4, NULL);
            INSERT INTO cfg.Template (Code, NameL10n, CreatedAt, CreatedByUserId) VALUES (N'TNC', N'{}', @t, 1);
            INSERT INTO cfg.TemplateVersion (TemplateId, Version, Status, CreatedAt, CreatedByUserId) VALUES (SCOPE_IDENTITY(), N'1', 0, @t, 1);
            SET @v = SCOPE_IDENTITY();
            INSERT INTO cfg.HeaderFieldDef (TemplateVersionId, Code, LabelL10n, Ordinal, DataType, LookupRegistryDefId)
            VALUES (@v, N'A', N'{}', 1, {{(int)CellDataType.Lookup}}, @reg), (@v, N'A_Name', N'{}', 2, {{(int)CellDataType.Lookup}}, @reg),
                   (@v, N'B', N'{}', 3, {{(int)CellDataType.Lookup}}, @reg), (@v, N'B_Name', N'{}', 4, {{(int)CellDataType.Unit}}, NULL);
            UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = @t, PublishedByUserId = 1 WHERE Id = @v;
            INSERT INTO sys_ecr.Language (Code, NameNative, Ordinal, IsDefault, IsActive) VALUES (N'code', N'Invented A', 7, 0, 1), (N'unitid', N'Invented B', 8, 0, 1);
            """);
        try
        {
            Assert.Equal(["reg_FCODE|Created|"], await world.RowsAsync("EXEC rpt.usp_GenerateRegistryViews @RegistryCode = N'FCODE'"));
            Assert.Equal(["hdr_TNC|Created|"], await world.RowsAsync(
                "DECLARE @id int = (SELECT Id FROM cfg.Template WHERE Code = N'TNC'); EXEC rpt.usp_GenerateHeaderViews @TemplateId = @id;"));
            foreach (var view in new[] { "reg_FCODE", "hdr_TNC" })
            {
                var columns = await world.ColumnsAsync(view);
                Assert.Contains("A_Name_Code", columns);
                Assert.Contains("B_Name_UnitId", columns);
                Assert.Contains("A_Name_Name_code", columns);
                Assert.Contains("B_Name_ru", columns);
            }
        }
        finally
        {
            await world.ExecuteAsync("DELETE FROM sys_ecr.Language WHERE Code IN (N'code', N'unitid');");
        }
    }

    /// <summary>
    /// FUEL and FUEL_Name are both links, and a language has the code id: our FUEL_Name_id would be the FUEL_Name_Id that holds the key of the
    /// second link. The key keeps its name, and the view is made.
    /// </summary>
    [Fact]
    public async Task A_name_that_a_column_of_the_view_has_already_is_left_out()
    {
        await world.ExecuteAsync($$"""
            DECLARE @t datetime2 = '2026-01-10', @v int, @a int, @reg int = (SELECT Id FROM cfg.RegistryDef WHERE Code = N'FTNA');
            INSERT INTO cfg.Template (Code, NameL10n, CreatedAt, CreatedByUserId) VALUES (N'TNI', N'{}', @t, 1);
            INSERT INTO cfg.TemplateVersion (TemplateId, Version, Status, CreatedAt, CreatedByUserId) VALUES (SCOPE_IDENTITY(), N'1', 0, @t, 1);
            SET @v = SCOPE_IDENTITY();
            INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal) VALUES (@v, N'S', N'{}', 1);
            INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode) VALUES (SCOPE_IDENTITY(), N'A', N'{}', 1, 0, 0);
            SET @a = SCOPE_IDENTITY();
            INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType, LookupRegistryDefId)
            VALUES (@a, N'FUEL', N'{}', 1, {{(int)CellDataType.Lookup}}, @reg), (@a, N'FUEL_Name', N'{}', 2, {{(int)CellDataType.Lookup}}, @reg);
            UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = @t, PublishedByUserId = 1 WHERE Id = @v;
            INSERT INTO sys_ecr.Language (Code, NameNative, Ordinal, IsDefault, IsActive) VALUES (N'id', N'Invented too', 8, 0, 1);
            """);
        try
        {
            await world.ExecuteAsync("EXEC rpt.usp_GenerateTemplateViews @MonthRouting = 0; EXEC rpt.usp_GenerateStableViews @MonthRouting = 0;");
            var columns = await world.ColumnsAsync("v_TNI_S_A");

            Assert.Single(columns, c => string.Equals(c, "FUEL_Name_id", StringComparison.OrdinalIgnoreCase));
            Assert.Contains("FUEL_Name_Id", columns);
            Assert.Contains("FUEL_Name_Name_id", columns);
            Assert.Contains("FUEL_Name_ru", columns);
        }
        finally
        {
            await world.ExecuteAsync("DELETE FROM sys_ecr.Language WHERE Code = N'id'; EXEC rpt.usp_GenerateTemplateViews @MonthRouting = 0; EXEC rpt.usp_GenerateStableViews @MonthRouting = 0;");
        }
    }
}

/// <summary>A database with four languages and three published templates: one for each layout, and one with more links than a view has room for.</summary>
public sealed class RptNameWorld : IAsyncLifetime
{
    private SqlServerFixture? _database;

    /// <summary>What the generator said about the views it made.</summary>
    public string Warnings { get; private set; } = string.Empty;

    /// <inheritdoc />
    public async Task InitializeAsync()
    {
        _database = SqlServerFixture.WithOwnDatabase("_names");
        await _database.InitializeAsync();
        await ExecuteAsync("""
            INSERT INTO sys_ecr.Language (Code, NameNative, Ordinal, IsDefault, IsActive) VALUES (N'xd', N'Invented', 9, 0, 1);
            INSERT INTO sys_ecr.UiString ([Key], LanguageCode, Value, ModifiedAt) VALUES (N'status.period.Open', N'xd', N'Is open xd', '2026-01-10');
            INSERT INTO uom.Unit (Code, SymbolL10n, NameL10n, DimensionId, FactorToBase, OffsetToBase, IsBase)
            SELECT TOP (1) N'f170u', SymbolL10n, N'{"en":"Unit en","ru":"Unit ru"}', DimensionId, 3, 0, 0 FROM uom.Unit ORDER BY Id;
            """);
        await TemplateAsync("TNA", layout: 0, links: 0);
        await TemplateAsync("TNB", layout: 1, links: 0);
        await TemplateAsync("TNW", layout: 0, links: 200);
        foreach (var rows in new[] { 6, 300, 1000 })
        {
            await TemplateAsync($"TNP{rows}", layout: 0, links: 0, rows);
        }

        await ExecuteAsync("UPDATE STATISTICS doc.CellValue; UPDATE STATISTICS doc.TableRow; UPDATE STATISTICS doc.TableInstance; UPDATE STATISTICS cfg.RowDef;");
        await ExecuteAsync("EXEC rpt.usp_GenerateTemplateViews @MonthRouting = 0");
        Warnings = string.Join('\n', await RowsAsync("EXEC rpt.usp_GenerateStableViews @MonthRouting = 0"));
        Warnings = string.Join('\n', Warnings.Split('\n').Where(line => !line.EndsWith('|')));
        await ExecuteAsync("EXEC rpt.usp_GenerateRegistryViews @RegistryCode = N'FTNA'; EXEC rpt.usp_GenerateHeaderViews;");
    }

    /// <inheritdoc />
    public Task DisposeAsync() => _database?.DisposeAsync() ?? Task.CompletedTask;

    /// <summary>The rows of a query, the values of each joined with a bar; of several queries in one text all rows, so that an error behind the first is not lost.</summary>
    internal async Task<List<string>> RowsAsync(string query)
    {
        await using var connection = new SqlConnection(_database!.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        command.CommandTimeout = 300;
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        do
        {
            while (await reader.ReadAsync())
            {
                rows.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetValue(i) switch
                {
                    DBNull => string.Empty,
                    bool flag => flag ? "1" : "0",
                    var value => Convert.ToString(value, CultureInfo.InvariantCulture),
                })));
            }
        }
        while (await reader.NextResultAsync());

        return rows;
    }

    /// <summary>What the application writes to its log when it makes the views of a version.</summary>
    internal async Task<List<string>> LogOfGenerationAsync(int templateVersionId)
    {
        var log = new Lines();
        await using var db = _database!.CreateContext();
        await new ReportViewGenerator(db, logger: log).GenerateAsync(templateVersionId, CancellationToken.None);
        return log.All;
    }

    /// <summary>The log and the error of a generation that cannot make every view.</summary>
    internal async Task<(List<string> Log, SqlException Error)> FailedGenerationAsync(int templateVersionId)
    {
        var log = new Lines();
        await using var db = _database!.CreateContext();
        var error = await Assert.ThrowsAsync<SqlException>(() => new ReportViewGenerator(db, logger: log).GenerateAsync(templateVersionId, CancellationToken.None));
        return (log.All, error);
    }

    private sealed class Lines : ILogger<ReportViewGenerator>
    {
        public List<string> All { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => All.Add(formatter(state, exception));
    }

    /// <summary>The count a query gives, the rows all steps of its plan read together, and the tables they are read from.</summary>
    internal async Task<(long Rows, long Read, HashSet<string> Tables)> CostAsync(string query)
    {
        await using var connection = new SqlConnection(_database!.ConnectionString);
        await connection.OpenAsync();
        var tables = new HashSet<string>(StringComparer.Ordinal);
        connection.InfoMessage += (_, message) => tables.UnionWith(Regex.Matches(message.Message, "'([^']+)'[^\\n]*?logical reads ").Select(m => m.Groups[1].Value));
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = $"SET STATISTICS IO, XML ON; {query};";
        long rows = 0, read = 0;
        await using var reader = await command.ExecuteReaderAsync();
        do
        {
            while (await reader.ReadAsync())
            {
                if (reader.FieldCount > 1)
                {
                    rows = reader.GetInt32(0);
                    continue;
                }

                read += XDocument.Parse(reader.GetString(0)).Descendants().Where(e => e.Name.LocalName == "RunTimeCountersPerThread")
                    .Sum(e => Math.Max((long?)e.Attribute("ActualRowsRead") ?? 0, (long?)e.Attribute("ActualRows") ?? 0));
            }
        }
        while (await reader.NextResultAsync());

        return (rows, read, tables);
    }

    internal Task<List<string>> ColumnsAsync(string view)
        => RowsAsync($"SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(N'rpt.{view}') ORDER BY column_id");

    internal async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(_database!.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// A published version with a link, a unit, two months, their sum, what is made of that sum, two numbers of no month and a text column that
    /// already has the name of a new one; two projects with a document each, the sheet renamed in one language and copied.
    /// </summary>
    private Task TemplateAsync(string code, int layout, int links, int rows = 2)
        => ExecuteAsync($$"""
            DECLARE @t datetime2 = '2026-01-10', @v int, @s int, @a int, @reg int, @kinds int, @p int, @d bigint, @copy bigint, @n int = 1;
            INSERT INTO cfg.Template (Code, NameL10n, CreatedAt, CreatedByUserId) VALUES (N'{{code}}', N'{}', @t, 1);
            INSERT INTO cfg.TemplateVersion (TemplateId, Version, Status, Layout, CreatedAt, CreatedByUserId) VALUES (SCOPE_IDENTITY(), N'1', 0, {{layout}}, @t, 1);
            SET @v = SCOPE_IDENTITY();
            INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal) VALUES (@v, N'S', N'{"en":"Sheet''s en","ru":"Sheet ru"}', 1);
            SET @s = SCOPE_IDENTITY();
            INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode) VALUES (@s, N'A', N'{"en":"Table en"}', 1, 0, 0);
            SET @a = SCOPE_IDENTITY();
            INSERT INTO cfg.RegistryDef (Code, NameL10n) VALUES (N'F{{code}}', N'{"ru":"Fuels ru"}');
            SET @reg = SCOPE_IDENTITY();
            INSERT INTO cfg.RegistryDef (Code, NameL10n) VALUES (N'K{{code}}', N'{}');
            SET @kinds = SCOPE_IDENTITY();
            INSERT INTO cfg.RegistryFieldDef (RegistryDefId, Code, NameL10n, DataType, Ordinal, RefRegistryDefId)
            VALUES (@reg, N'KIND', N'{}', {{(int)CellDataType.Lookup}}, 1, @kinds);
            INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, CreatedAt, CreatedByUserId)
            VALUES (@reg, N'DSL', N'{"ru":"Diesel ru"}', @t, 1), (@reg, N'GAS', N'{"en":"Gas en","xd":"Gas xd"}', @t, 1),
                   (@kinds, N'KIN', N'{"en":"Kind en","kz":"Kind kz"}', @t, 1);
            INSERT INTO dic.RegistryValue (RegistryEntryId, RegistryFieldDefId, ValueRefEntryId)
            SELECT e.Id, f.Id, k.Id FROM dic.RegistryEntry AS e JOIN cfg.RegistryFieldDef AS f ON f.RegistryDefId = @reg
              JOIN dic.RegistryEntry AS k ON k.RegistryDefId = @kinds WHERE e.RegistryDefId = @reg AND e.Code = N'DSL';

            INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType, LookupRegistryDefId, IsMonthColumn, MonthNumber)
            VALUES (@a, N'FUEL', N'{"en":"Fuel"}', 1, {{(int)CellDataType.Lookup}}, @reg, 0, NULL), (@a, N'FUEL_Name_en', N'{}', 2, {{(int)CellDataType.String}}, NULL, 0, NULL),
                   (@a, N'U', N'{}', 3, {{(int)CellDataType.Unit}}, NULL, 0, NULL),
                   (@a, N'W_M01', N'{"en":"Water en","ru":"Water ru","xd":"Water xd"}', 4, {{(int)CellDataType.Decimal}}, NULL, 1, 1),
                   (@a, N'W_M02', N'{}', 5, {{(int)CellDataType.Decimal}}, NULL, 1, 2),
                   (@a, N'Q', N'{}', 16, {{(int)CellDataType.Decimal}}, NULL, 0, NULL), (@a, N'Y', N'{}', 17, {{(int)CellDataType.Decimal}}, NULL, 0, NULL),
                   (@a, N'P1', N'{}', 18, {{(int)CellDataType.Decimal}}, NULL, 0, NULL), (@a, N'P2', N'{}', 19, {{(int)CellDataType.Decimal}}, NULL, 0, NULL);
            IF {{links}} > 0
                INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType, IsMonthColumn, MonthNumber)
                SELECT @a, CONCAT(N'W_M', RIGHT(CONCAT(N'0', m.No), 2)), N'{}', 3 + m.No, {{(int)CellDataType.Decimal}}, 1, m.No
                  FROM (VALUES (3), (4), (5), (6), (7), (8), (9), (10), (11), (12)) AS m (No);
            INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType, LookupRegistryDefId, IsMonthColumn)
            SELECT TOP ({{links}}) @a, CONCAT(N'L', x.No), N'{}', 100 + x.No, {{(int)CellDataType.Lookup}}, @reg, 0
              FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS No FROM sys.all_columns) AS x ORDER BY x.No;
            -- Q adds the months up, Y is made of Q, P2 of P1.
            INSERT INTO cfg.FormulaDef (TableDefId, Scope, ColumnDefId, Dialect, Expression, EvaluationOrder)
            SELECT @a, 0, Id, 0, N'x', 1 FROM cfg.ColumnDef WHERE TableDefId = @a AND Code IN (N'Q', N'Y', N'P2');
            INSERT INTO cfg.FormulaDependency (SourceKind, FormulaDefId, DependsOnKind, TableDefId, ColumnDefId, SortOrder)
            SELECT 0, f.Id, 0, @a, s.Id, s.Id FROM cfg.FormulaDef AS f JOIN cfg.ColumnDef AS o ON o.Id = f.ColumnDefId JOIN cfg.ColumnDef AS s ON s.TableDefId = @a
             WHERE f.TableDefId = @a AND (o.Code = N'Q' AND s.Code LIKE N'W%' OR o.Code = N'Y' AND s.Code = N'Q' OR o.Code = N'P2' AND s.Code = N'P1');
            INSERT INTO cfg.RowDef (TableDefId, RowKey, Ordinal, LabelL10n, RowKind) 
            SELECT TOP ({{rows}}) @a, CONCAT(N'R', x.No), x.No, N'{}', {{(int)RowKind.Item}} FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS No FROM sys.all_columns) AS x ORDER BY x.No;
            INSERT INTO cfg.HeaderFieldDef (TemplateVersionId, Code, LabelL10n, Ordinal, DataType, LookupRegistryDefId)
            VALUES (@v, N'PLACE', N'{}', 1, {{(int)CellDataType.Lookup}}, @reg);
            UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = @t, PublishedByUserId = 1 WHERE Id = @v;

            WHILE @n <= 2
            BEGIN
                INSERT INTO doc.Project (Code, NameL10n, PeriodStart, PeriodEnd, TemplateVersionId, PeriodKind, PeriodPolicyId, TimeZoneId, Status)
                VALUES (CONCAT(N'P', @n, N'{{code}}'), N'{}', '20260101', '20261231', @v, 0, (SELECT MIN(Id) FROM doc.PeriodPolicy), N'Asia/Atyrau', 1);
                SET @p = SCOPE_IDENTITY();
                INSERT INTO doc.Period (ProjectId, PeriodKey, Sequence, PeriodStart, PeriodEnd, State, ComputedOpenAt, ComputedGraceAt, ComputedCloseAt, StateChangedAt)
                VALUES (@p, 202601, 1, '20260101', '20260131', 0, @t, @t, @t, @t);
                INSERT INTO doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId)
                VALUES (@p, CONCAT(N'D', @n, N'{{code}}'), @t, 1, @t, 1);
                SET @d = SCOPE_IDENTITY();
                INSERT INTO doc.DocumentSheet (DocumentId, SheetDefId, NameOverrideL10n) VALUES (@d, @s, N'{"kz":"Own kz"}');
                SET @copy = SCOPE_IDENTITY();
                INSERT INTO doc.DocumentSheet (DocumentId, SheetDefId, CopyOfId, CopyOrdinal) VALUES (@d, @s, @copy, 2);
                SET @copy = SCOPE_IDENTITY();
                INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
                SELECT 202601, NEXT VALUE FOR doc.TableInstanceSeq, @d, @a, @t, @t, x.CopyId FROM (VALUES (NULL), (@copy)) AS x (CopyId);
                INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, ModifiedAt)
                SELECT 202601, NEXT VALUE FOR doc.TableRowSeq, ti.Id, rd.RowKey, rd.Id, rd.Ordinal, @t
                  FROM doc.TableInstance AS ti JOIN cfg.RowDef AS rd ON rd.TableDefId = @a WHERE ti.DocumentId = @d;
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueString, ValueRegistryEntryId, ValueUnitId, IsEmpty)
                SELECT 202601, r.Id, c.Id, @a,
                       CASE c.Code WHEN N'W_M01' THEN 3 WHEN N'W_M02' THEN 4 WHEN N'Q' THEN 7 WHEN N'Y' THEN 14 WHEN N'P1' THEN 2 WHEN N'P2' THEN 5 END,
                       CASE c.Code WHEN N'FUEL_Name_en' THEN N'typed' END,
                       CASE c.Code WHEN N'FUEL' THEN (SELECT Id FROM dic.RegistryEntry WHERE RegistryDefId = @reg AND Code = IIF(r.RowKey = N'R1', N'DSL', N'GAS')) END,
                       CASE c.Code WHEN N'U' THEN (SELECT Id FROM uom.Unit WHERE Code = N'f170u') END, 0
                  FROM doc.TableRow AS r JOIN doc.TableInstance AS ti ON ti.Id = r.TableInstanceId
                  JOIN cfg.ColumnDef AS c ON c.TableDefId = @a AND c.Ordinal < 20 AND c.Code NOT IN (N'W_M03', N'W_M04', N'W_M05', N'W_M06', N'W_M07', N'W_M08', N'W_M09', N'W_M10', N'W_M11', N'W_M12')
                 WHERE ti.DocumentId = @d;
                SET @n += 1;
            END;
            INSERT INTO doc.DocumentHeaderValue (DocumentId, HeaderFieldDefId, ValueRegistryEntryId)
            SELECT @d, h.Id, e.Id FROM cfg.HeaderFieldDef AS h JOIN dic.RegistryEntry AS e ON e.RegistryDefId = @reg AND e.Code = N'DSL' WHERE h.TemplateVersionId = @v;
            """);
}
