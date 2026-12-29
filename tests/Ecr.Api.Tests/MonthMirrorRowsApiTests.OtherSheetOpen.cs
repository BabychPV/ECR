// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.OtherSheetOpen.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

public abstract partial class MonthMirrorTestsBase
{
    private protected const string RowsColumn = "ROWX";
    private protected const string SharedRow = "SHARED";
    private protected const string JanuaryRow = "JANUARY";
    private protected const string OctoberRow = "OCTOBER";
}

/// <summary>
/// fx-migration-changes-approved-month: a number of the year in an approved January, in templates where January is calculated again after all:
/// a second sheet is open, a column of a month is calculated, or the months stand in rows. The kind of the formula says what may happen.
/// </summary>
public sealed partial class MonthMirrorMovedFormulaTests
{
    /// <summary>
    /// The next version would make 600 of the 500 the approved January shows. The formula reads no month, so the move is refused. The table stands
    /// in columns of months.
    /// </summary>
    /// <param name="monthFormula">A column of a month is calculated too.</param>
    /// <param name="otherSheet">The document has a second sheet, which nobody approved, so January is calculated again.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task A_move_keeps_the_number_of_an_approved_january_with_months_in_columns(bool monthFormula, bool otherSheet)
        => AfterAMoveAsync(
            async s =>
            {
                if (monthFormula)
                {
                    await AddMonthFormulaAsync(s).ConfigureAwait(false);
                }

                if (otherSheet)
                {
                    await AddOpenSheetAsync(s).ConfigureAwait(false);
                }
            },
            MovedColumn,
            rowKey: null);

    /// <summary>
    /// The sheet has a table with its months in rows, and October is open. The number of the year in the table beside it, in a row that
    /// belongs to every month, and in the row of January itself. The formulas read no month, so the move is refused.
    /// </summary>
    /// <param name="column">Column whose number is read.</param>
    /// <param name="rowKey">Row; <c>null</c> - the only row of the table with columns of months.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    [InlineData(MovedColumn, null)]
    [InlineData(RowsColumn, SharedRow)]
    [InlineData(RowsColumn, JanuaryRow)]
    public Task A_move_keeps_the_number_of_an_approved_january_with_months_in_rows(string column, string? rowKey)
        => AfterAMoveAsync(AddTableOfRowMonthsAsync, column, rowKey);

    /// <summary>
    /// No move: October's input is another one, the number of the year would be 600 today, January is approved with 500. The formula reads one
    /// month, so the number follows October, also in the approved months; it stays when the registry it reads too was changed after the approval.
    /// </summary>
    /// <param name="trigger">What asks for the calculation.</param>
    /// <param name="monthFormula">A column of a month is calculated too.</param>
    /// <param name="otherSheet">The document has a second sheet, which nobody approved.</param>
    /// <param name="expected">What the approved January shows in the end.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    [InlineData("edit in October", false, false, 600)]
    [InlineData("edit in October", true, false, 600)]
    [InlineData("registry", false, true, 500)]
    [InlineData("registry", true, false, 500)]
    [InlineData("registry", true, true, 500)]
    [InlineData("button of the project", false, true, 600)]
    [InlineData("button of the project", true, false, 600)]
    [InlineData("button of the project", true, true, 600)]
    public Task A_calculation_without_a_move_treats_the_number_of_an_approved_january_by_its_kind(
        string trigger, bool monthFormula, bool otherSheet, int expected)
        => OnYearlyPageAsync(
            FirstThreeMonths,
            async (s, app, client, page) =>
            {
                Assert.Equal(500m, await ShownInJanuaryAsync(client, page).ConfigureAwait(true));

                await AskForCalculationAsync(s, app, client, trigger).ConfigureAwait(true);
                await SettledNumberAsync(s, MovedColumn, s.RowKey).ConfigureAwait(true);

                var shown = await ShownInJanuaryAsync(client, page).ConfigureAwait(true);
                var marked = await JanuaryMarkedAsync(client, s).ConfigureAwait(true);
                var entries = await EntriesAsync(client, s, MovedColumn).ConfigureAwait(true);
                var said = $"Approved months 1, 2, 3 showed 500 and show {shown} after: {trigger}; "
                           + $"January is marked: {marked}, its issues: [{string.Join(", ", entries)}]. {await StateAsync(s).ConfigureAwait(true)}";
                output.WriteLine(said);
                Assert.True(shown == expected, $"Expected {expected}. {said}");
                if (expected == 500)
                {
                    Assert.True(marked || entries.Count > 0, $"Nothing says in January that the number is kept. {said}");
                }
            },
            beforeStart: async s =>
            {
                var edit = trigger.StartsWith("edit", StringComparison.Ordinal);
                await AddYearFormulaAsync(s, MovedColumn, readsRegistry: trigger == "registry", monthFormula, source: "M10").ConfigureAwait(false);

                // For an edit the person types 300 himself. Otherwise it is there already, and the calculation is still to come.
                await PutAsync(s, Oct, s.RowKey, "M10", edit ? 250m : 300m).ConfigureAwait(false);
                await PutCalculatedAsync(s, MovedColumn, 500m).ConfigureAwait(false);
                await MayCalculateAsync(s).ConfigureAwait(false);
                if (otherSheet)
                {
                    await AddOpenSheetAsync(s).ConfigureAwait(false);
                }
            });

    /// <summary>Moves the document to the next version, waits for the calculation, and reads one number the approved January holds.</summary>
    private async Task AfterAMoveAsync(Func<Scenario, Task> prepare, string column, string? rowKey)
    {
        var (target, user) = (0, string.Empty);
        try
        {
            await OnYearlyPageAsync(
                FirstThreeMonths,
                async (s, app, client, page) =>
                {
                    var row = rowKey ?? s.RowKey;
                    Assert.Equal(500m, (await StoredInJanuaryAsync(s, column).ConfigureAwait(false))[row]);
                    Assert.Equal(500m, await ShownInJanuaryAsync(client, page).ConfigureAwait(false));

                    using var move = await MoveToAsync(app, user, s, target, dryRun: false).ConfigureAwait(false);
                    output.WriteLine($"{(int)move.StatusCode}: {await move.Content.ReadAsStringAsync().ConfigureAwait(false)}");
                    if (move.StatusCode == HttpStatusCode.OK)
                    {
                        await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                        await SettledNumberAsync(s, column, row).ConfigureAwait(false);
                        await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                    }

                    var stored = await StoredInJanuaryAsync(s, column).ConfigureAwait(false);
                    var shown = rowKey is null ? await ShownInJanuaryAsync(client, page).ConfigureAwait(false) : stored.GetValueOrDefault(row);
                    var marked = await JanuaryMarkedAsync(client, s).ConfigureAwait(false);
                    var entries = await EntriesAsync(client, s, column).ConfigureAwait(false);
                    var said =
                        $"Approved months {string.Join(", ", FirstThreeMonths)} showed 500 and show {shown} after the move; the move answered "
                        + $"{(int)move.StatusCode}, January is marked: {marked}, its issues: [{string.Join(", ", entries)}]. "
                        + $"{column}: {string.Join(", ", stored.Select(n => $"{n.Key} = {n.Value}"))}. {await StateAsync(s).ConfigureAwait(false)}";
                    output.WriteLine(said);
                    Assert.True(shown == 500m, said);
                    Assert.True(move.StatusCode == HttpStatusCode.Conflict, $"The move is not refused. {said}");
                },
                beforeStart: async s =>
                {
                    await prepare(s).ConfigureAwait(false);

                    // The next version is a copy, and it is published at once: nobody may change a formula there. So the copy is made of the new
                    // formula, and the version of the document gets the old one back.
                    await SetRowsFormulaAsync(s, "600").ConfigureAwait(false);
                    (target, user) = await NextVersionAsync(s, "PLAIN", "500", "600", 500m).ConfigureAwait(false);
                    await SetRowsFormulaAsync(s, "500").ConfigureAwait(false);
                }).ConfigureAwait(false);
        }
        finally
        {
            await ForgetYearAsync(target).ConfigureAwait(false);
        }
    }

    /// <summary>The formula of the table with its months in rows, in the version of the document; without that table nothing happens.</summary>
    private static async Task SetRowsFormulaAsync(Scenario s, string expression)
    {
        var version = s.Doc.TemplateVersionId;
        await using var db = s.Builder.CreateContext();
        await db.FormulaDefs
            .Where(f => db.ColumnDefs.Any(c => c.Id == f.ColumnDefId && c.Code == RowsColumn && db.TableDefs.Any(
                t => t.Id == c.TableDefId && db.SheetDefs.Any(x => x.Id == t.SheetDefId && x.TemplateVersionId == version))))
            .ExecuteUpdateAsync(u => u.SetProperty(f => f.Expression, expression)).ConfigureAwait(false);
    }

    /// <summary>December's column is calculated: from January it is a calculated column of another owner.</summary>
    private static async Task AddMonthFormulaAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var formula = new FormulaDef(s.Doc.TableDefId, FormulaScope.Column, "1 + 1", ExpressionDialect.Template);
        formula.AssignColumn(s.ColumnIds["M12"]);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }
}

public abstract partial class MonthMirrorTestsBase
{
    /// <summary>A second sheet of the document with one table and no formula. Nothing of it is submitted or approved.</summary>
    private protected async Task AddOpenSheetAsync(Scenario s)
    {
        var code = $"OPEN{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        await using var db = s.Builder.CreateContext();
        var sheet = new SheetDef(s.Doc.TemplateVersionId, EcrCode.Create(code), InEnglish("Open sheet"), 90);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.DocumentSheets.Add(new DocumentSheet(s.Doc.DocumentId, sheet.Id));
        await db.SaveChangesAsync().ConfigureAwait(false);
        await AddTableAsync(s, sheet.Id, "OPENT", "NOTE", CellDataType.Decimal, [("OPENROW", null)]).ConfigureAwait(false);
    }

    /// <summary>
    /// A table with its months in rows on the sheet of the scenario: a row for every month of the year, January's and October's. All hold 500.
    /// </summary>
    private protected async Task AddTableOfRowMonthsAsync(Scenario s)
    {
        var column = await AddTableAsync(
                s, s.Doc.SheetDefId, "ROWT", RowsColumn, CellDataType.Formula, [(SharedRow, null), (JanuaryRow, 1), (OctoberRow, 10)])
            .ConfigureAwait(false);
        await using var db = s.Builder.CreateContext();
        var table = await db.ColumnDefs.Where(c => c.Id == column).Select(c => c.TableDefId).SingleAsync().ConfigureAwait(false);
        var formula = new FormulaDef(table, FormulaScope.Column, "500", ExpressionDialect.Template);
        formula.AssignColumn(column);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync().ConfigureAwait(false);
        Assert.Equal(3, await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
            SELECT r.PeriodKey, r.Id, {column}, {table}, 500, 1
              FROM doc.TableRow AS r
              JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE i.DocumentId = {s.Doc.DocumentId} AND i.TableDefId = {table} AND r.PeriodKey = {Jan}
            """).ConfigureAwait(false));
    }

    /// <summary>A table kept once for the year, in January, with one column and the rows of the template.</summary>
    /// <returns>The column.</returns>
    private protected async Task<int> AddTableAsync(
        Scenario s, int sheetDefId, string code, string columnCode, CellDataType type, (string Key, byte? Month)[] rows)
    {
        await using var db = s.Builder.CreateContext();
        var table = new TableDef(sheetDefId, EcrCode.Create(code), InEnglish(code), 90, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var column = new ColumnDef(table.Id, EcrCode.Create(columnCode), InEnglish(columnCode), 1, type);
        db.ColumnDefs.Add(column);
        var described = new List<RowDef>();
        foreach (var (key, month) in rows)
        {
            var row = new RowDef(table.Id, RowKey.Create(key), described.Count + 1, InEnglish(key), RowKind.Item);
            row.SetMonthNumber(month);
            described.Add(row);
        }

        db.RowDefs.AddRange(described);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var first = await loader.ReserveIdsAsync("doc.TableRowSeq", described.Count, CancellationToken.None).ConfigureAwait(false);
        db.TableInstances.Add(new TableInstance(new PeriodKey(Jan), instance, s.Doc.DocumentId, table.Id, Now));
        db.TableRows.AddRange(described.Select((r, i) => new TableRow(
            new PeriodKey(Jan), first + i, instance, RowKey.Create(r.RowKeyValue), r.Ordinal, Now, r.Id)));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return column.Id;
    }

    private protected static LocalizedText InEnglish(string text) => new(new Dictionary<string, string> { ["en"] = text });

    /// <summary>The number a calculation left in January, in a shared column of the table of the scenario.</summary>
    private protected static async Task PutCalculatedAsync(Scenario s, string columnCode, decimal number)
    {
        var january = (await RowAsync(s, Jan, s.RowKey).ConfigureAwait(false)).Id;
        await using var db = s.Builder.CreateContext();
        var column = await db.ColumnDefs.Where(c => c.TableDefId == s.Doc.TableDefId && c.Code == columnCode)
            .Select(c => c.Id).SingleAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
            VALUES ({Jan}, {january}, {column}, {s.Doc.TableDefId}, {number}, 1)
            """).ConfigureAwait(false);
    }

    /// <summary>What January holds in a column, by row; the version is the one the document has now.</summary>
    private protected static async Task<Dictionary<string, decimal?>> StoredInJanuaryAsync(Scenario s, string columnCode)
    {
        var document = s.Doc.DocumentId;
        await using var db = s.Builder.CreateContext();
        var numbers = await (
                from i in db.TableInstances.AsNoTracking()
                where i.DocumentId == document && i.PeriodKeyValue == Jan
                join c in db.ColumnDefs.AsNoTracking() on i.TableDefId equals c.TableDefId
                where c.Code == columnCode
                join r in db.TableRows.AsNoTracking()
                    on new { P = i.PeriodKeyValue, I = i.Id } equals new { P = r.PeriodKeyValue, I = r.TableInstanceId }
                where !r.IsDeleted
                select new
                {
                    r.RowKeyValue,
                    Number = db.CellValues.Where(v => v.PeriodKeyValue == Jan && v.TableRowId == r.Id && v.ColumnDefId == c.Id)
                        .Select(v => v.ValueNumeric).FirstOrDefault(),
                })
            .ToListAsync().ConfigureAwait(false);
        return numbers.ToDictionary(n => n.RowKeyValue, n => n.Number, StringComparer.Ordinal);
    }

    /// <summary>
    /// Waits until the number is another one, or fifteen seconds after the last job of the document ended: a number that stays must not look
    /// so only because the calculation has not begun.
    /// </summary>
    private protected static async Task SettledNumberAsync(Scenario s, string columnCode, string rowKey)
    {
        var quiet = 0;
        for (var i = 0; i < 600 && quiet < 75; i++)
        {
            if ((await StoredInJanuaryAsync(s, columnCode).ConfigureAwait(false)).GetValueOrDefault(rowKey) != 500m)
            {
                break;
            }

            quiet = await NothingRunsAsync(s).ConfigureAwait(false) ? quiet + 1 : 0;
            await Task.Delay(200).ConfigureAwait(false);
        }

        await QuietAsync(s).ConfigureAwait(false);
    }

    /// <summary>As <see cref="MarkedAsync"/>, for a document that may have another sheet.</summary>
    private protected static async Task<bool> JanuaryMarkedAsync(HttpClient client, Scenario s)
    {
        using var card = JsonDocument.Parse(
            await ReadAsync(client, $"/api/v1/documents/{s.Doc.DocumentId}?periodKey={Jan}").ConfigureAwait(false));
        return card.RootElement.GetProperty("sheets").EnumerateArray()
            .Where(sheet => sheet.GetProperty("code").GetString() == s.Doc.SheetCode)
            .Any(sheet => sheet.GetProperty("recalculatedAfterSubmission").GetBoolean() || sheet.GetProperty("recalculatedAfterInputClosed").GetBoolean());
    }

    private protected static async Task AskForCalculationAsync(Scenario s, EcrApiFactory app, HttpClient client, string trigger)
    {
        string job;
        switch (trigger)
        {
            case "edit in October":
                await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, Oct, s.RowKey, ("M10", 300m))).ConfigureAwait(false);
                return;
            case "registry":
                await using (var db = s.Builder.CreateContext())
                {
                    var registry = await db.RegistryUses.AsNoTracking()
                        .Where(u => u.SourceKind == RegistryUse.TemplateFormulaSource
                                    && db.FormulaDefs.Any(f => f.Id == u.SourceId && f.TableDefId == s.Doc.TableDefId))
                        .Select(u => u.RegistryDefId).SingleAsync().ConfigureAwait(false);
                    var now = DateTime.UtcNow;
                    await db.RegistryDefs.Where(r => r.Id == registry)
                        .ExecuteUpdateAsync(u => u.SetProperty(r => r.DataChangedAt, now)).ConfigureAwait(false);
                    await using var scope = app.Services.CreateAsyncScope();
                    job = await scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>().EnqueueAsync<IRegistryImpactRecalculationJob>(
                        new { RegistryDefId = registry, DocumentIds = new[] { s.Doc.DocumentId }, Reason = "changed" },
                        CancellationToken.None).ConfigureAwait(false);
                }

                break;
            default:
                var answer = await ExpectAsync(
                    app, HttpStatusCode.Accepted,
                    client.PostAsJsonAsync(
                        new Uri(string.Create(CultureInfo.InvariantCulture, $"/api/v1/projects/{s.Doc.ProjectId}/recalculate"), UriKind.Relative),
                        new { periodKey = (int?)null })).ConfigureAwait(false);
                job = JsonDocument.Parse(answer).RootElement.GetProperty("jobId").GetString()!;
                break;
        }

        // Neither of these two jobs carries the document, and one that has failed would only look finished: it is waited for by its id.
        var state = "not found";
        for (var i = 0; i < 300 && (state is "not found" or "Queued" or "Running"); i++)
        {
            await Task.Delay(200).ConfigureAwait(false);
            await using var db = s.Builder.CreateContext();
            state = (await db.Database.SqlQuery<string>($"SELECT State AS [Value] FROM itg.JobProgress WHERE JobId = {job}")
                .ToListAsync().ConfigureAwait(false)).SingleOrDefault() ?? "not found";
        }

        Assert.True(state == "Succeeded", $"{trigger}: the job {job} is {state}. {app.ErrorsText}");
    }
}
