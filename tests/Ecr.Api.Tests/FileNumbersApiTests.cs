// tests/Ecr.Api.Tests/FileNumbersApiTests.cs
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using Ecr.Adapters.Excel;
using Ecr.Application.Ports;
using Ecr.Calculations;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// One cell, one number: a file (JSON, CSV, Excel) holds for the same person, month and table exactly what the grid shows, and the import
/// of that file finds nothing to change. On two layouts: one document for the year (a column belongs to its own month) and a copy per month.
/// </summary>
/// <remarks>
/// The grid is the reference; the controls name the numbers, so that two empty answers do not pass as equal. Synthetic data only.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage4)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed partial class FileNumbersApiTests(SqlServerFixture sql)
{
    private const string Password = "S3cret!pass";
    private const int Rows = 6, CalculationRow = 2;
    private const int Jan = 202601, Mar = 202603, Nov = 202611;
    private static readonly DateTime Now = new(2026, 3, 15, 10, 0, 0, DateTimeKind.Utc);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>A column owned by another month and the month cell of a calculation row: the number of the grid in every format.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Every_file_holds_the_numbers_of_the_grid(bool year)
    {
        var s = await ArrangeAsync(year).ConfigureAwait(true);
        var user = await UserAsync(s.Doc).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, user).ConfigureAwait(true);

        var grid = await GridAsync(app, client, s).ConfigureAwait(true);
        AssertShown(s, year, grid);
        await AssertFilesAsync(app, client, s, grid).ConfigureAwait(true);
    }

    /// <summary>R4: an approved month keeps the results of its approval when a binding changes afterwards, in the files too.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Files_of_an_approved_month_keep_the_bindings_of_its_approval(bool year)
    {
        var s = await ArrangeAsync(year).ConfigureAwait(true);
        var user = await UserAsync(s.Doc).ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await using var tx = await db.Database.BeginTransactionAsync().ConfigureAwait(true);
            var content = await new ApprovedContentStore(db).CaptureAsync(s.Doc.SheetDefId, CancellationToken.None).ConfigureAwait(true);
            var state = new ApprovalState(s.Doc.DocumentId, s.Doc.SheetDefId, year ? Nov : Mar);
            state.Submit(1, Now);
            state.Approve(1, Now);
            state.HoldApprovedContent(content.BindingSetId, content.RowMark);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync().ConfigureAwait(true);
            Assert.Equal(1, await db.Database.ExecuteSqlAsync(
                $"UPDATE cfg.CalculationBinding SET OutputCode = N'OUT_LATER' WHERE TableDefId = {s.Doc.TableDefId} AND OutputCode = N'OUT_CC11'").ConfigureAwait(true));
            await tx.CommitAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, user).ConfigureAwait(true);

        var grid = await GridAsync(app, client, s).ConfigureAwait(true);
        AssertShown(s, year, grid);
        await AssertFilesAsync(app, client, s, grid).ConfigureAwait(true);
    }

    /// <summary>A role of one month gets in the file what the grid gives it, never the numbers of a month it does not have.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_reader_of_some_months_gets_no_more_in_a_file_than_in_the_grid(bool year)
    {
        var s = await ArrangeAsync(year).ConfigureAwait(true);
        var user = await UserAsync(s.Doc, onlyMonth: Mar).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, user).ConfigureAwait(true);

        var grid = await GridAsync(app, client, s).ConfigureAwait(true);
        var files = await AssertFilesAsync(app, client, s, grid).ConfigureAwait(true);

        Assert.Contains(grid.Keys, k => k.Column == s.Codes["M3"]);
        if (year)
        {
            foreach (var shown in files.Append(grid))
            {
                Assert.DoesNotContain(shown.Keys, k => k.Column == s.Codes["CC11"] || k.Column == s.Codes["M11"] || k.Column == s.Codes["C2"]);
            }
        }
    }

    /// <summary>The unchanged file finds no difference, not even a warning, and writes nothing.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_unchanged_file_imports_without_a_difference(bool year)
    {
        var s = await ArrangeAsync(year).ConfigureAwait(true);
        var user = await UserAsync(s.Doc).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, user).ConfigureAwait(true);
        var before = await StoredAsync(s).ConfigureAwait(true);

        var preview = await PreviewAsync(app, client, s, await ExportAsync(app, client, s, "xlsx").ConfigureAwait(true)).ConfigureAwait(true);

        foreach (var list in new[] { "changes", "rejected", "conflicts", "overwritable" })
        {
            Assert.True(preview.GetProperty(list).GetArrayLength() == 0, $"{list}: {preview.GetProperty(list).GetRawText()}");
        }

        await ApplyAsync(app, client, s, preview).ConfigureAwait(true);
        Assert.Equal(before, await StoredAsync(s).ConfigureAwait(true));
    }

    /// <summary>
    /// A file whose calculated numbers differ from the grid now (exported before a calculation, before this repair, or edited by hand):
    /// each of them is a warning <c>ECR-CELL-4221</c>, none is written; the person's own edit in the same file is.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Other_numbers_of_calculated_cells_in_a_file_are_skipped_and_the_rest_is_written(bool year)
    {
        var s = await ArrangeAsync(year).ConfigureAwait(true);
        var user = await UserAsync(s.Doc).ConfigureAwait(true);
        using var app = WithoutRecalculation();
        using var client = await SignInAsync(app, user).ConfigureAwait(true);
        var file = await ExportAsync(app, client, s, "xlsx").ConfigureAwait(true);
        var edited = (Row: s.RowKeys[1], Column: s.Codes["M3"]);
        var typed = (Row: s.RowKeys[0], Column: s.Codes["CC11"]);
        var typedInCalculationRow = (Row: s.RowKeys[CalculationRow], Column: s.Codes["M3"]);
        file = Edit(file, (edited, 4321m), (typed, 5m), (typedInCalculationRow, 6m));

        // Calculated again after the export: the file repeats the older numbers of CC11 in the other rows.
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await db.Database.ExecuteSqlAsync(
                $"UPDATE calc.CalculationResult SET Value = Value + 1000 WHERE DocumentId = {s.Doc.DocumentId} AND OutputCode = N'OUT_CC11'").ConfigureAwait(true);
        }

        var grid = await GridAsync(app, client, s).ConfigureAwait(true);
        var preview = await PreviewAsync(app, client, s, file).ConfigureAwait(true);

        var change = Assert.Single(preview.GetProperty("changes").EnumerateArray());
        Assert.Equal(edited, (change.GetProperty("rowKey").GetString()!, change.GetProperty("columnCode").GetString()!));
        var warnings = preview.GetProperty("rejected").EnumerateArray()
            .ToDictionary(r => (Row: r.GetProperty("rowKey").GetString()!, Column: r.GetProperty("columnCode").GetString()!));
        Assert.All(warnings.Values, w => Assert.Equal("ECR-CELL-4221", w.GetProperty("reasonCode").GetString()));
        Assert.Equal("err.ECR-CELL-4221.importCalculated", warnings[typed].GetProperty("messageKey").GetString());
        Assert.Equal("err.ECR-CELL-4221.importCalculated", warnings[typedInCalculationRow].GetProperty("messageKey").GetString());
        Assert.Equal("err.ECR-CELL-4221.importCalculatedStale", warnings[(s.RowKeys[1], s.Codes["CC11"])].GetProperty("messageKey").GetString());

        await ApplyAsync(app, client, s, preview).ConfigureAwait(true);

        var after = await GridAsync(app, client, s).ConfigureAwait(true);
        Assert.Equal("4321", after[edited]);
        grid.Remove(edited);
        after.Remove(edited);
        AssertSame("grid after the import", grid, after);
        Assert.Empty(await RecalculationsAsync(s).ConfigureAwait(true));
    }

    /// <summary>
    /// A cell nobody filled shows the default of its row or column (B175): the files hold it, and it is what a calculation takes. A cell
    /// left empty on purpose and a row whose default takes the column's away stay empty.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Files_hold_the_defaults_the_grid_shows_and_a_calculation_takes(bool year)
    {
        var s = await WithDefaultsAsync(await ArrangeAsync(year).ConfigureAwait(true)).ConfigureAwait(true);
        var user = await UserAsync(s.Doc).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, user).ConfigureAwait(true);
        var grid = await GridAsync(app, client, s).ConfigureAwait(true);

        var shown = new Dictionary<(string Row, string Column), string?>
        {
            [(s.RowKeys[0], s.Codes["M3"])] = "1.5",
            [(s.RowKeys[1], s.Codes["M3"])] = null,
            [(s.RowKeys[4], s.Codes["M3"])] = "0.25",
            [(s.RowKeys[5], s.Codes["M3"])] = null,
            [(s.RowKeys[0], s.Codes["M11"])] = "2.5",
            [(s.RowKeys[0], s.Codes["L"])] = "RUN",
        };
        Assert.All(shown, cell => Assert.Equal(cell.Value, grid.GetValueOrDefault(cell.Key)));

        using (var scope = app.Services.CreateScope())
        {
            var inputs = await scope.ServiceProvider.GetRequiredService<CalculationInputBuilder>().BuildAsync(
                s.Doc.TableInstanceId, [.. s.RowKeys], new PeriodKey(Mar),
                new MethodologyDescriptor(
                    1, 1, "ANY", "1.0", CalculationLevel.Configuration, NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off),
                CancellationToken.None).ConfigureAwait(true);
            foreach (var (cell, expected) in shown)
            {
                var argument = inputs.Single(i => i.SourceRowKey == cell.Row).Arguments.SingleOrDefault(a => a.ArgumentCode == cell.Column);
                var taken = cell.Column == s.Codes["L"]
                    ? argument?.EntryId is null ? null : "RUN"
                    : Text(argument?.Value?.ToString(CultureInfo.InvariantCulture));
                Assert.True(expected == taken, $"{cell}: grid {expected ?? "-"}, calculation {taken ?? "-"}");
            }
        }

        await AssertFilesAsync(app, client, s, grid).ConfigureAwait(true);
    }

    /// <summary>A default in a file is not a person's edit: neither the unchanged file nor one from before (the cell is blank) writes it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_default_in_a_file_is_not_an_edit(bool year)
    {
        var s = await WithDefaultsAsync(await ArrangeAsync(year).ConfigureAwait(true)).ConfigureAwait(true);
        var user = await UserAsync(s.Doc).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, user).ConfigureAwait(true);
        var stored = await StoredAsync(s).ConfigureAwait(true);
        var file = await ExportAsync(app, client, s, "xlsx").ConfigureAwait(true);

        // A file from before: the cells of the defaults were left blank, and its fingerprints say so.
        byte[] earlier;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var columns = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == s.Doc.TableDefId && c.DefaultValue != null)
                .Select(c => new { c.Id, c.DefaultValue }).ToListAsync().ConfigureAwait(true);
            var rows = await db.Database.SqlQuery<RowDefaultsText>(
                $"SELECT Id, CellDefaultsJson AS Text FROM cfg.RowDef WHERE TableDefId = {s.Doc.TableDefId} AND CellDefaultsJson IS NOT NULL")
                .ToListAsync().ConfigureAwait(true);
            Assert.Equal((3, 2), (columns.Count, rows.Count));
            await db.Database.ExecuteSqlAsync($"""
                UPDATE cfg.ColumnDef SET DefaultValue = NULL WHERE TableDefId = {s.Doc.TableDefId};
                UPDATE cfg.RowDef SET CellDefaultsJson = NULL WHERE TableDefId = {s.Doc.TableDefId};
                """).ConfigureAwait(true);
            using (var before = new EcrApiFactory(sql))
            {
                using var person = await SignInAsync(before, user).ConfigureAwait(true);
                earlier = await ExportAsync(before, person, s, "xlsx").ConfigureAwait(true);
            }

            foreach (var column in columns)
            {
                await db.Database.ExecuteSqlAsync($"UPDATE cfg.ColumnDef SET DefaultValue = {column.DefaultValue} WHERE Id = {column.Id}").ConfigureAwait(true);
            }

            foreach (var row in rows)
            {
                await db.Database.ExecuteSqlAsync($"UPDATE cfg.RowDef SET CellDefaultsJson = {row.Text} WHERE Id = {row.Id}").ConfigureAwait(true);
            }
        }

        Assert.DoesNotContain((s.RowKeys[0], s.Codes["M3"]), ReadExcel(earlier, instanceId: null).Keys);

        foreach (var (name, book) in new[] { ("unchanged", file), ("without defaults", earlier) })
        {
            var preview = await PreviewAsync(app, client, s, book).ConfigureAwait(true);
            foreach (var list in new[] { "changes", "rejected", "conflicts", "overwritable" })
            {
                Assert.True(
                    preview.GetProperty(list).GetArrayLength() == 0, $"{name}, {list}: {preview.GetProperty(list).GetRawText()}");
            }

            await ApplyAsync(app, client, s, preview).ConfigureAwait(true);
            Assert.True(stored == await StoredAsync(s).ConfigureAwait(true), $"{name}: something was stored");
        }

        // Another number in such a cell is an edit.
        var edited = (Row: s.RowKeys[0], Column: s.Codes["M3"]);
        var typed = await PreviewAsync(app, client, s, Edit(file, (edited, 7m))).ConfigureAwait(true);
        var change = Assert.Single(typed.GetProperty("changes").EnumerateArray());
        Assert.Equal(edited, (change.GetProperty("rowKey").GetString()!, change.GetProperty("columnCode").GetString()!));
        await ApplyAsync(app, client, s, typed).ConfigureAwait(true);
        Assert.Equal("7", (await GridAsync(app, client, s).ConfigureAwait(true))[edited]);
    }

    /// <summary>
    /// Defaults: column M3 (own month) 1.5, M11 (another month) 2.5, a list column L; row 4 has its own 0.25 for M3, row 5 takes the
    /// default of M3 away. No cell of M3 is stored in rows 0, 4, 5, row 1 is empty on purpose, M11 is not stored in row 0.
    /// </summary>
    private async Task<Scenario> WithDefaultsAsync(Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var registry = new RegistryDef(
            EcrCode.Create($"FN{Guid.NewGuid():N}"[..12].ToUpperInvariant()),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "State" }), isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RegistryEntries.Add(new RegistryEntry(
            registry.Id, EcrCode.Create("RUN"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Running" }), 1, Now));
        var list = new ColumnDef(
            s.Doc.TableDefId, EcrCode.Create($"L_{s.Doc.TableDefId}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "L" }), 300, CellDataType.Lookup);
        list.SetLookup(registry.Id);
        db.ColumnDefs.Add(list);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var (m3, m11) = (s.Doc.MonthColumnDefIds[2], s.Doc.MonthColumnDefIds[10]);
        var own = JsonSerializer.Serialize(new Dictionary<string, string> { [s.Codes["M3"]] = "0.25" });
        var none = JsonSerializer.Serialize(new Dictionary<string, string> { [s.Codes["M3"]] = "" });
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE cfg.ColumnDef SET DefaultValue = CASE Id WHEN {m3} THEN N'1.5' WHEN {m11} THEN N'2.5' ELSE N'RUN' END
             WHERE Id IN ({m3}, {m11}, {list.Id});
            UPDATE cfg.RowDef SET CellDefaultsJson = CASE Id WHEN {s.Doc.RowDefIds[4]} THEN {own} ELSE {none} END
             WHERE Id IN ({s.Doc.RowDefIds[4]}, {s.Doc.RowDefIds[5]});
            DELETE v FROM doc.CellValue AS v
              JOIN doc.TableRow AS r ON r.PeriodKey = v.PeriodKey AND r.Id = v.TableRowId
              JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE i.DocumentId = {s.Doc.DocumentId}
               AND ((v.ColumnDefId = {m3} AND r.RowKey IN ({s.RowKeys[0]}, {s.RowKeys[1]}, {s.RowKeys[4]}, {s.RowKeys[5]}))
                 OR (v.ColumnDefId = {m11} AND r.RowKey = {s.RowKeys[0]}));
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, IsCalculated, IsEmpty)
            SELECT r.PeriodKey, r.Id, {m3}, {s.Doc.TableDefId}, 0, 1
              FROM doc.TableRow AS r
             WHERE r.PeriodKey = {Mar} AND r.TableInstanceId = {s.Doc.TableInstanceId} AND r.RowKey = {s.RowKeys[1]};
            """).ConfigureAwait(false);
        s.Codes["L"] = list.Code;
        return s;
    }

    /// <summary>The special numbers really stand in the grid, else equality with it proves little.</summary>
    private static void AssertShown(Scenario s, bool year, Dictionary<(string Row, string Column), string> grid)
    {
        Assert.Equal(year ? "111" : "999", grid[(s.RowKeys[0], s.Codes["CC11"])]);
        Assert.Equal("33", grid[(s.RowKeys[CalculationRow], s.Codes["M3"])]);
        if (year)
        {
            Assert.Equal("77", grid[(s.RowKeys[CalculationRow], s.Codes["M11"])]);
        }
    }

    private static async Task<List<Dictionary<(string Row, string Column), string>>> AssertFilesAsync(
        EcrApiFactory app, HttpClient client, Scenario s, Dictionary<(string Row, string Column), string> grid)
    {
        var files = new List<Dictionary<(string Row, string Column), string>>();
        foreach (var (format, read) in new (string, Func<byte[], Dictionary<(string Row, string Column), string>>)[]
                 {
                     ("json", ReadJson), ("csv", ReadCsv), ("xlsx", file => ReadExcel(file, instanceId: null)),
                 })
        {
            files.Add(read(await ExportAsync(app, client, s, format).ConfigureAwait(false)));
            AssertSame(format, grid, files[^1]);
        }

        return files;
    }

    private static void AssertSame(
        string name, Dictionary<(string Row, string Column), string> expected, Dictionary<(string Row, string Column), string> actual)
    {
        var differences = expected.Keys.Union(actual.Keys)
            .Where(k => expected.GetValueOrDefault(k) != actual.GetValueOrDefault(k))
            .Select(k => $"{k.Row}/{k.Column}: grid {expected.GetValueOrDefault(k) ?? "-"}, {name} {actual.GetValueOrDefault(k) ?? "-"}")
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.True(differences.Count == 0, $"{name}: {differences.Count} differences\n{string.Join('\n', differences.Take(15))}");
    }

    private static string? TextOf(JsonElement owner, string property)
        => owner.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? Text(string? value)
        => string.IsNullOrEmpty(value) ? null
            : decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                ? number.ToString("0.################", CultureInfo.InvariantCulture)
                : value;

    private static void Put(Dictionary<(string Row, string Column), string> cells, string row, string column, string? value)
    {
        if (Text(value) is { } text)
        {
            cells.Add((row, column), text);
        }
    }

    private static async Task<Dictionary<(string Row, string Column), string>> GridAsync(
        EcrApiFactory app, HttpClient client, Scenario s, long? instanceId = null)
    {
        using var response = await client.GetAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/tables/{instanceId ?? s.Doc.TableInstanceId}", UriKind.Relative)).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"grid: {response.StatusCode} {body}\n{app.ErrorsText}");
        using var slice = JsonDocument.Parse(body);
        var cells = new Dictionary<(string Row, string Column), string>();
        var columnDefaults = slice.RootElement.GetProperty("columns").EnumerateArray()
            .ToDictionary(c => c.GetProperty("code").GetString()!, c => TextOf(c, "defaultValue"));
        foreach (var row in slice.RootElement.GetProperty("rows").EnumerateArray())
        {
            var key = row.GetProperty("rowKey").GetString()!;
            var stored = row.GetProperty("cells");
            foreach (var cell in stored.EnumerateObject())
            {
                Put(cells, key, cell.Name, cell.Value.ToString());
            }

            // A cell that is not in the slice shows the default of its row, else of its column; one with null was left empty on purpose.
            var rowDefaults = row.TryGetProperty("defaults", out var own) && own.ValueKind == JsonValueKind.Object ? own : default;
            foreach (var (code, columnDefault) in columnDefaults.Where(c => !stored.TryGetProperty(c.Key, out _)))
            {
                Put(cells, key, code, rowDefaults.ValueKind == JsonValueKind.Object ? TextOf(rowDefaults, code) ?? columnDefault : columnDefault);
            }
        }

        return cells;
    }

    private static Dictionary<(string Row, string Column), string> ReadJson(byte[] file)
    {
        using var json = JsonDocument.Parse(file);
        var cells = new Dictionary<(string Row, string Column), string>();
        foreach (var row in json.RootElement.GetProperty("tables").EnumerateArray().SelectMany(t => t.GetProperty("rows").EnumerateArray()))
        {
            foreach (var cell in row.GetProperty("values").EnumerateObject())
            {
                Put(cells, row.GetProperty("rowKey").GetString()!, cell.Name, cell.Value.ToString());
            }
        }

        return cells;
    }

    private static Dictionary<(string Row, string Column), string> ReadCsv(byte[] file)
    {
        using var zip = new ZipArchive(new MemoryStream(file), ZipArchiveMode.Read);
        var cells = new Dictionary<(string Row, string Column), string>();

        // What the page says besides the values (old results, for one) is in a file of its own.
        using var reader = new StreamReader(Assert.Single(zip.Entries, e => e.FullName != "000-notes.csv").Open(), Encoding.UTF8);

        // Keys, codes, numbers and the words of this scenario need no quotes.
        var lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r').Split(',')).ToList();
        foreach (var line in lines.Skip(1))
        {
            for (var i = 1; i < line.Length; i++)
            {
                Put(cells, line[0].Trim('"'), lines[0][i].Trim('"'), line[i].Trim('"'));
            }
        }

        return cells;
    }

    /// <summary>The columns the notes of a CSV file call out of date; no other note is expected.</summary>
    private static List<string> OutOfDateColumns(byte[] file)
    {
        using var zip = new ZipArchive(new MemoryStream(file), ZipArchiveMode.Read);
        if (zip.GetEntry("000-notes.csv") is not { } notes)
        {
            return [];
        }

        using var reader = new StreamReader(notes.Open(), Encoding.UTF8);
        var lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r').Split(',')).Skip(1).ToList();
        Assert.All(lines, l => Assert.Equal((5, "", "out of date"), (l.Length, l[2].Trim('"'), l[4].Trim('"'))));
        return [.. lines.Select(l => l[3].Trim('"'))];
    }

    private static Dictionary<(string Row, string Column), string> ReadExcel(byte[] file, long? instanceId)
    {
        using var workbook = new XLWorkbook(new MemoryStream(file));
        var cells = new Dictionary<(string Row, string Column), string>();
        foreach (var block in MapOf(workbook).Tables.Where(t => instanceId is null || t.TableInstanceId == instanceId))
        {
            var sheet = workbook.Worksheet(block.SheetName);
            foreach (var row in block.Rows)
            {
                foreach (var column in block.Columns)
                {
                    Put(cells, row.RowKey, column.Code, sheet.Cell(row.Number, column.Number).Value.ToString(CultureInfo.InvariantCulture));
                }
            }
        }

        return cells;
    }

    private static byte[] Edit(byte[] file, params ((string Row, string Column) Cell, decimal Value)[] edits)
    {
        using var workbook = new XLWorkbook(new MemoryStream(file));
        var block = Assert.Single(MapOf(workbook).Tables);
        foreach (var (cell, value) in edits)
        {
            var target = workbook.Worksheet(block.SheetName).Cell(
                block.Rows.Single(r => r.RowKey == cell.Row).Number, block.Columns.Single(c => c.Code == cell.Column).Number);
            target.Value = value;
        }

        using var saved = new MemoryStream();
        workbook.SaveAs(saved);
        return saved.ToArray();
    }

    private static ExcelWorkbookMap MapOf(XLWorkbook workbook)
        => JsonSerializer.Deserialize<ExcelWorkbookMap>(
            string.Concat(workbook.Worksheet(ExcelWorkbookMap.SheetName).Column(1).CellsUsed()
                .OrderBy(c => c.Address.RowNumber).Select(c => c.GetString())),
            Web)!;

    private static async Task<byte[]> ExportAsync(EcrApiFactory app, HttpClient client, Scenario s, string format)
    {
        var root = $"/api/v1/documents/{s.Doc.DocumentId}/export";
        using var start = await client.PostAsJsonAsync(
            new Uri(root, UriKind.Relative),
            new { includeFormulas = false, includeStyles = false, language = "en", periodKey = Mar, format }).ConfigureAwait(false);
        Assert.True(start.StatusCode == HttpStatusCode.Accepted, $"export: {start.StatusCode}: {app.ErrorsText}");
        var jobId = (await start.Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(false)).GetProperty("jobId").GetString()!;
        JsonElement job = default;
        for (var deadline = DateTime.UtcNow.AddSeconds(60); DateTime.UtcNow < deadline; await Task.Delay(200).ConfigureAwait(false))
        {
            job = await client.GetFromJsonAsync<JsonElement>(
                new Uri($"/api/v1/jobs/{Uri.EscapeDataString(jobId)}", UriKind.Relative)).ConfigureAwait(false);
            if (job.GetProperty("state").GetString() is not ("Queued" or "Running"))
            {
                break;
            }
        }

        Assert.True(job.GetProperty("state").GetString() == "Succeeded", $"{job.GetRawText()}\n{app.ErrorsText}");
        using var file = await client.GetAsync(new Uri($"{root}/{job.GetProperty("message").GetString()}", UriKind.Relative)).ConfigureAwait(false);
        Assert.True(file.StatusCode == HttpStatusCode.OK, $"file: {file.StatusCode}: {app.ErrorsText}");
        return await file.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
    }

    private static async Task<JsonElement> PreviewAsync(EcrApiFactory app, HttpClient client, Scenario s, byte[] book)
    {
        using var content = new MultipartFormDataContent();
        using var file = new ByteArrayContent(book);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        content.Add(file, "file", "book.xlsx");
        using var response = await client.PostAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/import/preview", UriKind.Relative), content).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"preview: {response.StatusCode} {body}\n{app.ErrorsText}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task ApplyAsync(EcrApiFactory app, HttpClient client, Scenario s, JsonElement preview)
    {
        using var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/import/apply", UriKind.Relative),
            new { previewToken = preview.GetProperty("previewToken").GetString() }).ConfigureAwait(false);
        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            $"apply: {response.StatusCode} {await response.Content.ReadAsStringAsync().ConfigureAwait(false)}\n{app.ErrorsText}");
    }

    /// <summary>
    /// A host that does not calculate after an edit. The numbers of <see cref="ArrangeAsync"/> are written down, no methodology gives them: the
    /// recalculation an edit queues makes a run without them the current one, at any moment between the grid and the last file.
    /// </summary>
    private EcrApiFactory WithoutRecalculation()
        => new(sql) { Settings = new Dictionary<string, string> { [EditAutoRecalculation.EnabledKey] = "false" } };

    /// <summary>The calculations by methodologies queued for the document, whatever became of them. The job of the formulas runs always and makes no run.</summary>
    private async Task<List<string>> RecalculationsAsync(Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        return await db.Database.SqlQuery<string>(
                $"SELECT CONCAT(JobCode, N' ', [State]) AS Value FROM itg.JobProgress WHERE DocumentId = {s.Doc.DocumentId} AND JobCode LIKE N'%.IRecalculationJob'")
            .ToListAsync().ConfigureAwait(false);
    }

    /// <summary>Everything the document stores in cells, all months.</summary>
    private async Task<string> StoredAsync(Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        return (await db.Database.SqlQuery<string>($"""
            SELECT CONCAT(COUNT(*), N':', CHECKSUM_AGG(CHECKSUM(
                       v.PeriodKey, v.TableRowId, v.ColumnDefId, v.ValueNumeric, v.ValueString, v.IsEmpty, v.IsCalculated))) AS Value
              FROM doc.CellValue AS v
              JOIN doc.TableRow AS r ON r.PeriodKey = v.PeriodKey AND r.Id = v.TableRowId
              JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE i.DocumentId = {s.Doc.DocumentId}
            """).ToListAsync().ConfigureAwait(false)).Single();
    }

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"sign-in: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    private async Task<string> UserAsync(TestDocument doc, int? onlyMonth = null)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var role = new Role(
            EcrCode.Create($"R{Guid.NewGuid():N}"[..12].ToUpperInvariant()),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "File numbers" }));
        var name = $"fn_{Guid.NewGuid():N}"[..20];
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Roles.Add(role);
        db.Users.Add(user);
        await db.SaveChangesAsync().ConfigureAwait(false);
        foreach (var permission in new[] { "Document.View", "Document.Export", "Document.Import" })
        {
            db.RolePermissions.Add(new RolePermission(role.Id, permission));
        }

        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, GrantLevel.Submit));
        var assignment = new RoleAssignment(role.Id, user.Id, null);
        if (onlyMonth is { } month)
        {
            assignment.SetScope(RoleAssignmentScope.Create(
                [doc.ProjectId], periodFrom: new PeriodKey(month), periodTo: new PeriodKey(month)));
        }

        db.RoleAssignments.Add(assignment);
        await db.SaveChangesAsync().ConfigureAwait(false);
        return name;
    }

    private sealed record RowDefaultsText(int Id, string Text);

    private sealed record Scenario(TestDocument Doc, Dictionary<string, string> Codes, IReadOnlyList<string> RowKeys);

    /// <summary>
    /// March document: C1 (text), C2, C3, M1..M12, <c>Calculated</c> CC11 of November and CM of March (chosen by the text of C1), one
    /// calculation row. The numbers of January, March and November name their month: 1xxx, 3xxx, 11xxx; some cells are absent, some empty.
    /// </summary>
    private async Task<Scenario> ArrangeAsync(bool year)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            Mar, columnCount: 3, rowCount: Rows, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12).ConfigureAwait(false);
        var codes = new Dictionary<string, string>(StringComparer.Ordinal);
        int versionId;
        await using (var db = builder.CreateContext())
        {
            var methodology = new Methodology(
                EcrCode.Create($"FN{Guid.NewGuid():N}"[..10].ToUpperInvariant()),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "File numbers" }));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync().ConfigureAwait(false);
            var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, Now);
            db.MethodologyVersions.Add(version);
            foreach (var (name, month, match) in new[]
                     {
                         ("CC11", 11, "{}"),
                         ("CM", 3, $$"""{"{{doc.ColumnDefIds[0]}}":"pick"}"""),
                     })
            {
                var column = new ColumnDef(
                    doc.TableDefId, EcrCode.Create($"{name}_{doc.TableDefId}"),
                    new LocalizedText(new Dictionary<string, string> { ["en"] = name }), 200 + month, CellDataType.Calculated);
                column.SetMonth(true, (byte)month);
                db.ColumnDefs.Add(column);
                await db.SaveChangesAsync().ConfigureAwait(false);
                db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, column.Id, methodology.Id, $"OUT_{name}", match));
            }

            var template = await db.TemplateVersions.SingleAsync(v => v.Id == doc.TemplateVersionId).ConfigureAwait(false);
            if (year)
            {
                db.Entry(template).Property(v => v.Layout).CurrentValue = TemplateLayout.YearWithMonthColumns;
            }

            db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
            for (var m = 1; m <= 12; m++)
            {
                var key = (2026 * 100) + m;
                var period = key == Mar
                    ? await db.Periods.SingleAsync(p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == Mar).ConfigureAwait(false)
                    : db.Periods.Add(new Period(
                        doc.ProjectId, new PeriodKey(key), (byte)m,
                        new DateOnly(2026, m, 1), new DateOnly(2026, m, DateTime.DaysInMonth(2026, m)))).Entity;
                period.AdvanceTo(PeriodState.Open, Now);
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
            versionId = version.Id;
            foreach (var column in await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == doc.TableDefId).ToListAsync().ConfigureAwait(false))
            {
                codes.Add(column.Code[..column.Code.IndexOf('_', StringComparison.Ordinal)], column.Code);
            }
        }

        await builder.AddPeriodInstanceAsync(doc, new PeriodKey(Jan)).ConfigureAwait(false);
        var november = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(Nov)).ConfigureAwait(false);
        await using (var db = builder.CreateContext())
        {
            var rowKeys = await db.TableRows.AsNoTracking()
                .Where(r => r.PeriodKeyValue == Mar && r.TableInstanceId == doc.TableInstanceId)
                .OrderBy(r => r.Ordinal).Select(r => r.RowKeyValue).ToListAsync().ConfigureAwait(false);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE cfg.RowDef SET CalculationRole = {(byte)RowCalculationRole.Calculated}, IsReadOnly = 1 WHERE Id = {doc.RowDefIds[CalculationRow]};
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueString, IsCalculated, IsEmpty)
                SELECT x.PeriodKey, x.RowId, x.ColumnId, x.TableDefId,
                       CASE WHEN x.NoValue = 1 OR x.DataType = 0 THEN NULL ELSE x.Num END,
                       CASE WHEN x.NoValue = 1 OR x.DataType <> 0 THEN NULL WHEN x.Ordinal % 2 = 0 THEN N'pick' ELSE N'other' END,
                       0, x.NoValue
                  FROM (SELECT r.PeriodKey, r.Id AS RowId, r.Ordinal, c.Id AS ColumnId, c.TableDefId, c.DataType,
                               (r.PeriodKey % 100) * 1000 + (r.Ordinal * 7 + c.Ordinal * 3) % 90 AS Num,
                               CASE WHEN c.DataType <> 0 AND (r.Ordinal + c.Ordinal) % 7 = 0 THEN 1 ELSE 0 END AS NoValue,
                               r.Ordinal + c.Ordinal * 2 AS Mix
                          FROM doc.TableRow AS r
                          JOIN doc.TableInstance AS ti ON ti.PeriodKey = r.PeriodKey AND ti.Id = r.TableInstanceId
                          JOIN cfg.ColumnDef AS c ON c.TableDefId = ti.TableDefId AND c.DataType <> {(int)CellDataType.Calculated}
                         WHERE ti.DocumentId = {doc.DocumentId}) AS x
                 WHERE x.DataType = 0 OR x.Mix % 5 <> 0
                """).ConfigureAwait(false);

            var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false);
            foreach (var (period, instance, outputs) in new[]
                     {
                         (Mar, doc.TableInstanceId, new[] { ("OUT_CM", 500m, -1), ("OUT_CC11", 999m, -1), (codes["M3"], 33m, CalculationRow) }),
                         (Nov, november.TableInstanceId, new[] { ("OUT_CC11", 111m, -1), (codes["M11"], 77m, CalculationRow) }),
                     })
            {
                var run = new CalculationRun(doc.ProjectId, period, triggeredByUserId: null, Now);
                run.Complete("Succeeded", Now.AddMinutes(1), "{}", errorMessage: null);
                run.MakeCurrent();
                db.CalculationRuns.Add(run);
                await db.SaveChangesAsync().ConfigureAwait(false);
                foreach (var (code, value, onlyRow) in outputs)
                {
                    var keys = JsonSerializer.Serialize(onlyRow < 0 ? rowKeys : [rowKeys[onlyRow]]);
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO calc.CalculationResult
                            (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
                        SELECT NEXT VALUE FOR calc.CalculationResultSeq, {run.Id}, {versionId}, {period}, {doc.DocumentId},
                               CAST(j.value AS nvarchar(100)), {code}, {value}, {unit}, {instance}
                          FROM OPENJSON({keys}) AS j
                        """).ConfigureAwait(false);
                }
            }

            return new Scenario(doc, codes, rowKeys);
        }
    }
}
