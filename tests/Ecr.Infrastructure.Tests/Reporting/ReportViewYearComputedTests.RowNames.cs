using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// F161: a report shows the fixed rows of a table by their names, in every language the names are written in, and knows what a row is: its
/// kind, the row above it and its month. The languages here are invented: a report finds them in the names.
/// </summary>
public sealed partial class ReportViewYearComputedTests
{
    private static readonly string[] RowFacts = ["_RowParentKey", "_RowMonth", "_RowKind"];

    /// <summary>A few steps down an index for a row, its parent and the month above it.</summary>
    private const int PagesOfARow = 20;

    private sealed record RowSpec(string Key, RowKind Kind, string? Parent = null, byte? Month = null, string? Xb = null, string? Xc = null, string? Xa = null);

    /// <summary>A heading with a month, two rows under it (the second without a name), the row that adds them up, a balance, a note and a heading that adds up.</summary>
    private static readonly RowSpec[] NamedRows =
    [
        new("G", RowKind.Group, Month: 3, Xb: "Group b", Xc: "Group c"),
        new("I1", RowKind.Item, Parent: "G", Xb: "First b", Xc: "First c"),
        new("I2", RowKind.Item, Parent: "I1"),
        new("SUM", RowKind.Item, Xb: "Sum b"),
        new("BAL", RowKind.Balance, Month: 4, Xc: "Balance c"),
        new("NOTE", RowKind.Note, Xb: "Note b", Xc: "Note c"),
        new("GSUM", RowKind.Group, Xb: "Group sum b"),
    ];

    private static readonly string[] NamedValues =
    [
        "BAL|Balance||4||Balance c", "G|Group||3|Group b|Group c", "GSUM|Total|||Group sum b|", "I1|Item|G|3|First b|First c", "I2|Item|I1|3||",
        "NOTE|Note|||Note b|Note c", "SUM|Total|||Sum b|",
    ];

    [Fact]
    [Trait("Requirement", "F161")]
    public async Task A_report_shows_the_name_the_kind_the_parent_and_the_month_of_a_fixed_row()
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddNamedVersionAsync(templateId, "1", NamedRows);
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            await NamedInstanceAsync(doc, 209905, v, [.. NamedRows.Select(r => r.Key), "ADDED"]);
            await GenerateAsync(v.VersionId, routing: false);

            foreach (var view in new[] { $"v_{tpl}_S_T_v1", $"v_{tpl}_S_T", $"v_{tpl}_S_T_v1_m", $"v_{tpl}_S_T_m" }.Select(Sanitize))
            {
                var columns = await ViewColumnsAsync(view);
                Assert.True(
                    WithoutSheetNames(columns).TakeLast(5).SequenceEqual([.. RowFacts, "_RowName_xb", "_RowName_xc"]), $"{view}: {string.Join(", ", columns)}");
                Assert.Equal(["ADDED|||||", .. NamedValues], await RowTextsAsync(view, doc, "[_RowName_xb]", "[_RowName_xc]"));
            }

            // The long views belong to all templates: the names stand there as they are kept, all languages together.
            var expected = new[] { "RowNameL10n", "RowParentKey", "RowMonth", "RowKind" };
            Assert.Equal(expected, (await ViewColumnsAsync("v_DocumentCells")).Where(expected.Contains));
            Assert.Equal(expected, (await ViewColumnsAsync("v_DocumentCellsByPermit")).Where(expected.Contains));
            Assert.Equal(
                ["ADDED|||||", .. NamedValues],
                (await QueryAsync("SELECT RowKey, RowKind, RowParentKey, RowMonth, JSON_VALUE(RowNameL10n, N'$.xb'), JSON_VALUE(RowNameL10n, N'$.xc') "
                                  + $"FROM rpt.v_DocumentCells WHERE DocumentId = {doc} ORDER BY RowKey")).Select(Join));
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>F170: the names of the sheet stand behind those of the rows, one for each language of the application (RptNameViewTests).</summary>
    private static IEnumerable<string> WithoutSheetNames(IEnumerable<string> columns)
        => columns.Where(c => !c.StartsWith("_SheetName_", StringComparison.Ordinal));

    /// <summary>A template whose rows have no names has no column for them, and one with another language has that one only.</summary>
    [Theory]
    [Trait("Requirement", "F161")]
    [InlineData(null, new string[0])]
    [InlineData("Other", new[] { "_RowName_xa" })]
    public async Task Every_template_gives_the_languages_of_its_own_names(string? name, string[] languages)
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddNamedVersionAsync(templateId, "1", [new("ONLY", RowKind.Item, Xa: name)]);
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            await NamedInstanceAsync(doc, 209905, v, "ONLY");
            await GenerateAsync(v.VersionId, routing: false);

            var view = Sanitize($"v_{tpl}_S_T");
            Assert.Equal([.. RowFacts, .. languages], WithoutSheetNames(await ViewColumnsAsync(view)).SkipWhile(c => c != RowFacts[0]));
            if (name is not null)
            {
                Assert.Equal(["ONLY|Item|||Other"], await RowTextsAsync(view, doc, "[_RowName_xa]"));
            }
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>
    /// The second version names a row anew and brings a language that comes first in the alphabet. Every month keeps the name of its own
    /// version, the new column stands last, and what was made before - a data set with its own list of columns, a view with SELECT * - goes on.
    /// </summary>
    [Fact]
    [Trait("Requirement", "F161")]
    public async Task A_language_added_later_comes_last_and_a_month_keeps_the_name_of_its_version()
    {
        var star = "rpt.[star_" + Guid.NewGuid().ToString("N")[..10] + "]";
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var first = await AddNamedVersionAsync(templateId, "1", [new("I1", RowKind.Item, Xb: "Old b", Xc: "Old c")]);
            var doc = await NewDocumentAsync(first.VersionId, PeriodKind.Monthly);
            await NamedInstanceAsync(doc, 209905, first, "I1");
            await GenerateAsync(first.VersionId, routing: false);
            var view = Sanitize($"v_{tpl}_S_T");
            var before = await ViewColumnsAsync(view);
            var dataset = await PublishNamesAsync(tpl, "_RowName_xc");
            await ExecuteAsync($"CREATE VIEW {star} AS SELECT * FROM rpt.[{view}]");

            var second = await AddNamedVersionAsync(templateId, "2", [new("I1", RowKind.Item, Xa: "New a", Xb: "New b", Xc: "New c")]);
            await NamedInstanceAsync(doc, 209906, second, "I1");
            await GenerateAsync(second.VersionId, routing: false);
            await using (var db = _sql.CreateContext())
            {
                await new ReportDatasetViewGenerator(db).GenerateAsync(null, default);
            }

            Assert.Equal([.. before, "_RowName_xa"], await ViewColumnsAsync(view));
            Assert.Equal(
                ["209905||Old b|Old c", "209906|New a|New b|New c"],
                (await QueryAsync($"SELECT _PeriodKey, _RowName_xa, _RowName_xb, _RowName_xc FROM rpt.[{view}] WHERE _DocumentId = {doc} ORDER BY _PeriodKey")).Select(Join));
            Assert.Equal(
                ["209905|Old c|7", "209906|New c|7"],
                (await QueryAsync($"SELECT _PeriodKey, [RowName], CAST([Amount] AS int) FROM rpt.[{dataset}] WHERE _DocumentId = {doc} ORDER BY _PeriodKey")).Select(Join));

            // SELECT * keeps the columns it was made with until it is refreshed; they still hold what their names say.
            string[] read = ["209905|I1|Old b|Old c", "209906|I1|New b|New c"];
            var ask = $"SELECT _PeriodKey, _RowKey, _RowName_xb, _RowName_xc FROM {star} WHERE _DocumentId = {doc} ORDER BY _PeriodKey";
            Assert.Equal(read, (await QueryAsync(ask)).Select(Join));
            await ExecuteAsync($"EXEC sys.sp_refreshview N'{star}'");
            Assert.Equal(read, (await QueryAsync(ask)).Select(Join));
            Assert.Equal("New a", (await QueryAsync($"SELECT _RowName_xa FROM {star} WHERE _DocumentId = {doc} AND _PeriodKey = 209906"))[0][0]);
        }
        finally
        {
            await ExecuteAsync($"DROP VIEW IF EXISTS {star}");
            await CleanupAsync();
        }
    }

    /// <summary>A language written into the names of a published version later: the views are made again by themselves, its column comes last.</summary>
    [Fact]
    [Trait("Requirement", "F161")]
    public async Task A_language_written_into_a_published_version_is_seen()
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddNamedVersionAsync(templateId, "1", [new("I1", RowKind.Item, Xb: "One b")]);
            await GenerateAsync(v.VersionId, routing: false);
            await RunIfChangedAsync();
            var view = Sanitize($"v_{tpl}_S_T");
            var before = await ViewColumnsAsync(view);

            await ExecuteAsync($$"""UPDATE cfg.RowDef SET LabelL10n = N'{"xa":"One a","xb":"One b"}' WHERE TableDefId = {{v.TableId}}""");
            await RunIfChangedAsync();

            Assert.Equal([.. before, "_RowName_xa"], await ViewColumnsAsync(view));
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>
    /// Each column of a row is asked alone: together they get another plan, and that hid a column that went through all formulas for every row.
    /// A report of all rows may go to the definitions once, and to the rows above a row for its month; it never reads a table for every row.
    /// </summary>
    [Fact]
    [Trait("Requirement", "F161")]
    public async Task Each_column_of_a_row_asked_alone_reads_the_definitions_once()
    {
        const int Added = 3000;
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddNamedVersionAsync(templateId, "1", NamedRows, Added);
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            await NamedInstanceAsync(doc, 209905, v, [.. NamedRows.Select(r => r.Key), .. Enumerable.Range(1, Added).Select(n => $"X{n}")]);
            await GenerateAsync(v.VersionId, routing: false);
            var once = (long)(await QueryAsync("""
                SELECT SUM(p.used_page_count) FROM sys.dm_db_partition_stats AS p
                 WHERE p.object_id IN (OBJECT_ID(N'cfg.RowDef'), OBJECT_ID(N'cfg.FormulaDef'), OBJECT_ID(N'cfg.FormulaDependency'))
                """)).Single()[0]!;

            var dear = new List<string>();
            var told = new List<string>();
            foreach (var (view, key, document, columns) in new[]
                     {
                         (Sanitize($"v_{tpl}_S_T"), "_RowKey", "_DocumentId", new[] { "_RowName_xb", "_RowParentKey", "_RowMonth", "_RowKind" }),
                         ("v_DocumentCells", "RowKey", "DocumentId", new[] { "RowNameL10n", "RowParentKey", "RowMonth", "RowKind" }),
                     })
            {
                var (rows, without) = await PagesAsync($"SELECT COUNT([{key}]) FROM rpt.[{view}] WHERE {document} = {doc}");
                Assert.Equal(Added + NamedRows.Length, rows);
                foreach (var column in columns)
                {
                    var (_, pages) = await PagesAsync($"SELECT COUNT([{column}]) FROM rpt.[{view}] WHERE {document} = {doc}");
                    told.Add($"{column} {without} -> {pages}");
                    if (pages - without > (4 * once) + (PagesOfARow * rows))
                    {
                        dear.Add($"{column} of {(view == "v_DocumentCells" ? view : "the table view")}");
                    }
                }
            }

            Assert.True(dear.Count == 0, $"Read for every row: {string.Join(", ", dear)}. Pages for {Added} rows (definitions: {once}): {string.Join("; ", told)}");
        }
        finally
        {
            await CleanupAsync();
        }
    }

    private async Task RunIfChangedAsync()
    {
        foreach (var procedure in new[] { "rpt.usp_GenerateTemplateViews", "rpt.usp_GenerateStableViews" })
        {
            _ = await QueryAsync($"EXEC {procedure} @TemplateVersionId = NULL, @OnlyIfChanged = 1");
        }
    }

    private async Task<List<string>> ViewColumnsAsync(string view)
        => [.. (await QueryAsync($"SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(N'rpt.[{view}]', N'V') ORDER BY column_id")).Select(r => (string)r[0]!)];

    private async Task<List<string>> RowTextsAsync(string view, long doc, params string[] names)
        => [.. (await QueryAsync($"SELECT DISTINCT _RowKey, _RowKind, _RowParentKey, _RowMonth, {string.Join(", ", names)} FROM rpt.[{view}] "
                                 + $"WHERE _DocumentId = {doc} ORDER BY _RowKey")).Select(Join)];

    private static string Join(object?[] row) => string.Join("|", row);

    /// <summary>
    /// Sheet S, table T with a number typed (N), one of a month (N_M05) and the given rows; the row SUM is made of I1 by a formula, and so is each of
    /// the <paramref name="added"/> rows X1, X2... under G. They come before the publication: a published version takes no rows.
    /// </summary>
    private async Task<Version> AddNamedVersionAsync(int templateId, string number, RowSpec[] rows, int added = 0)
    {
        await using var db = _sql.CreateContext();
        var version = new TemplateVersion(templateId, number, 1, Now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();
        _versions.Add(version.Id);
        var sheet = new SheetDef(version.Id, EcrCode.Create("S"), Name("S"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(sheet.Id, EcrCode.Create("T"), Name("T"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Mixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var typed = new ColumnDef(table.Id, EcrCode.Create("N"), Name("N"), 1, CellDataType.Decimal);
        var ofMonth = new ColumnDef(table.Id, EcrCode.Create("N_M05"), Name("N_M05"), 2, CellDataType.Decimal);
        ofMonth.SetMonth(true, 5);
        db.ColumnDefs.AddRange(typed, ofMonth);

        var built = new Dictionary<string, RowDef>(StringComparer.Ordinal);
        foreach (var spec in rows)
        {
            var names = new Dictionary<string, string>();
            foreach (var (language, name) in new[] { ("xb", spec.Xb), ("xc", spec.Xc), ("xa", spec.Xa) })
            {
                if (name is not null)
                {
                    names[language] = name;
                }
            }

            var row = new RowDef(table.Id, RowKey.Create(spec.Key), built.Count + 1, new LocalizedText(names), spec.Kind);
            row.SetMonthNumber(spec.Month);
            row.SetParent(spec.Parent is null ? null : built[spec.Parent].Id);
            db.RowDefs.Add(row);
            await db.SaveChangesAsync();
            built[spec.Key] = row;
        }

        // I2 is worked out from its own row: that does not make it a total.
        foreach (var (key, from) in new[] { ("SUM", "I1"), ("GSUM", "I1"), ("I2", "I2") }.Where(f => built.ContainsKey(f.Item1)))
        {
            var formula = new FormulaDef(table.Id, FormulaScope.Cell, "1", ExpressionDialect.Template);
            formula.AssignCell(built[key].Id, typed.Id);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync();
            db.FormulaDependencies.Add(FormulaDependency.ForFormula(formula.Id, 0, table.Id, from, ofMonth.Id, null, null, 0));
        }

        await db.SaveChangesAsync();
        if (added > 0)
        {
            await ExecuteAsync($"""
                INSERT INTO cfg.RowDef (TableDefId, RowKey, Ordinal, LabelL10n, RowKind, ParentRowDefId)
                SELECT {table.Id}, CONCAT(N'X', n.No), 100 + n.No, (SELECT CONCAT(N'Added ', n.No) AS xb FOR JSON PATH, WITHOUT_ARRAY_WRAPPER), {(int)RowKind.Item},
                       (SELECT Id FROM cfg.RowDef WHERE TableDefId = {table.Id} AND RowKey = N'G')
                  FROM (SELECT TOP ({added}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS No FROM sys.all_columns AS o CROSS JOIN sys.all_columns AS p) AS n;
                INSERT INTO cfg.FormulaDef (TableDefId, Scope, ColumnDefId, RowDefId, Dialect, Expression)
                SELECT f.TableDefId, f.Scope, f.ColumnDefId, x.Id, f.Dialect, f.Expression
                  FROM cfg.FormulaDef AS f JOIN cfg.RowDef AS s ON s.Id = f.RowDefId AND s.RowKey = N'SUM'
                  JOIN cfg.RowDef AS x ON x.TableDefId = f.TableDefId AND x.RowKey LIKE N'X%'
                 WHERE f.TableDefId = {table.Id};
                INSERT INTO cfg.FormulaDependency (SourceKind, FormulaDefId, DependsOnKind, TableDefId, RowKey, ColumnDefId, SortOrder)
                SELECT 0, f.Id, 0, f.TableDefId, N'I1', f.ColumnDefId, 0
                  FROM cfg.FormulaDef AS f JOIN cfg.RowDef AS x ON x.Id = f.RowDefId AND x.RowKey LIKE N'X%'
                 WHERE f.TableDefId = {table.Id};
                """);
        }

        version.Publish(1, Now);
        await db.SaveChangesAsync();
        return new Version(version.Id, table.Id, new Dictionary<string, int>(StringComparer.Ordinal) { ["N"] = typed.Id, ["N_M05"] = ofMonth.Id });
    }

    /// <summary>The table of a month with the given rows, 7 typed into each.</summary>
    private async Task NamedInstanceAsync(long documentId, int periodKey, Version table, params string[] rowKeys)
    {
        var loader = new BulkCellLoader(_sql.ConnectionString, 1000);
        var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        var rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", rowKeys.Length, CancellationToken.None);
        var key = new PeriodKey(periodKey);
        await using (var db = _sql.CreateContext())
        {
            db.TableInstances.Add(new TableInstance(key, instanceId, documentId, table.TableId, Now));
            for (var i = 0; i < rowKeys.Length; i++)
            {
                db.TableRows.Add(new TableRow(key, rowId + i, instanceId, RowKey.Create(rowKeys[i]), i + 1, Now));
            }

            await db.SaveChangesAsync();
        }

        await ExecuteAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric)
            SELECT PeriodKey, Id, {table.Cols["N"]}, {table.TableId}, 7 FROM doc.TableRow WHERE PeriodKey = {periodKey} AND TableInstanceId = {instanceId}
            """);
    }

    private async Task<string> PublishNamesAsync(string template, string nameColumn)
    {
        var code = "Names" + Guid.NewGuid().ToString("N")[..10];
        var spec = new ReportDatasetSpec(
            ReportDatasetSpec.CurrentSchema, code, new Dictionary<string, string> { ["en"] = code }, null, null,
            [new DatasetColumnSpec("RowName", ReportDatasetColumnKind.Text), new DatasetColumnSpec("Amount", ReportDatasetColumnKind.Number)],
            [
                new DatasetSourceSpec(
                    null, template, "S", "T", ReportDatasetSourceShape.Wide, null, null, null, null, null,
                    new Dictionary<string, DatasetMapSpec>
                    {
                        ["RowName"] = new(ReportDatasetMapKind.Column, Column: nameColumn),
                        ["Amount"] = new(ReportDatasetMapKind.Column, Column: "N"),
                    },
                    null),
            ]);
        await using var db = _sql.CreateContext();
        var store = new ReportDatasetStore(db);
        var id = (await store.CreateAsync(spec, Now, default))!.Value;
        var draft = await store.GetDraftAsync(id, default);
        Assert.NotNull(await store.PublishDraftAsync(id, draft!.RowVersion, 1, "test", Now, default));
        var result = Assert.Single(await new ReportDatasetViewGenerator(db).GenerateAsync(id, default));
        Assert.True(result.Action == "Created", $"{result.Action}: {result.Warning}");
        return result.ViewName;
    }
}
