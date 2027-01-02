// tests/Ecr.Api.Tests/NeverOpenedMonthsApiTests.cs
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F441: a new document of a year, January is the only month anybody has opened. The months whose formulas read January, or a month calculated
/// from it, hold their numbers after the first number is typed, and after a person presses Recalculate in January.
/// </summary>
/// <remarks>The edit and the press go over HTTP; the worker of the host runs the jobs.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Stage, TestCategories.Stage3)]
[Trait("Finding", "F441")]
public sealed class NeverOpenedMonthsApiTests(SqlServerFixture sql)
{
    private const string Password = "Never-Opened-26!";
    private const int Year = 2026;
    private const int Approved = 3;
    private const decimal Typed = 5m;

    private static readonly DateTime Now = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>What the formula of a month reads.</summary>
    public enum Formulas
    {
        /// <summary>The month before, twice.</summary>
        Chain,

        /// <summary>January, twice.</summary>
        January,

        /// <summary>Every month has a table of its own, and the formulas read the month before: one the input, the other the first one.</summary>
        OwnTables,
    }

    private sealed record World(TestDocumentBuilder Builder, TestDocument Doc, string UserName, string RowKey, string InputCode, int[] Calculated);

    [Theory]
    [InlineData(Formulas.Chain, false)]
    [InlineData(Formulas.Chain, true)]
    [InlineData(Formulas.January, false)]
    [InlineData(Formulas.January, true)]
    public async Task Months_nobody_has_opened_hold_their_numbers(Formulas formulas, bool byPress)
    {
        var (numbers, text) = await RunAsync(formulas, byPress, approved: null);

        for (var (m, expected) = (1, Typed); m <= 12; m++)
        {
            Assert.True(numbers.GetValueOrDefault(m) == expected, $"Month {m} has to be {expected}.\n{text}");
            expected = formulas == Formulas.Chain ? expected * 2 : Typed * 2;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_approved_month_stays_as_it_is(bool byPress)
    {
        var (numbers, text) = await RunAsync(Formulas.January, byPress, Approved);

        Assert.True(!numbers.ContainsKey(Approved), $"The approved month got a number.\n{text}");
        Assert.True(Enumerable.Range(2, 11).Where(m => m != Approved).All(m => numbers.GetValueOrDefault(m) == Typed * 2), text);
    }

    /// <summary>The months have tables of their own, and February and March read the month before.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Months_with_tables_of_their_own_hold_their_numbers_too(bool byPress, bool opened)
    {
        var (numbers, text) = await RunAsync(Formulas.OwnTables, byPress, approved: null, opened);

        Assert.True(numbers.GetValueOrDefault(2) == Typed * 2, $"February has to be {Typed * 2}.\n{text}");
        Assert.True(numbers.GetValueOrDefault(3) == Typed * 6, $"March has to be {Typed * 6}.\n{text}");
    }

    /// <summary>
    /// January was calculated before the other months were readers without tables, and nobody types into it any more: a person opens February, and
    /// it holds its number, and so do the months after it.
    /// </summary>
    [Theory]
    [InlineData(Formulas.Chain)]
    [InlineData(Formulas.OwnTables)]
    public async Task A_month_is_calculated_when_it_is_opened_for_the_first_time(Formulas formulas)
    {
        var (numbers, text) = await RunAsync(formulas, byPress: true, approved: null, open: 2);

        Assert.True(numbers.GetValueOrDefault(2) == Typed * 2, $"February has to be {Typed * 2}.\n{text}");
        var march = formulas == Formulas.Chain ? Typed * 4 : Typed * 6;
        Assert.True(numbers.GetValueOrDefault(3) == march, $"March has to be {march}.\n{text}");
    }

    private async Task<(Dictionary<int, decimal?> Numbers, string Text)> RunAsync(Formulas formulas, bool byPress, int? approved, bool opened = false, int? open = null)
    {
        var w = await ArrangeAsync(formulas, byPress, approved);
        for (var m = 2; opened && m <= 3; m++)
        {
            await w.Builder.AddPeriodInstanceAsync(w.Doc, new PeriodKey(Key(m)));
        }

        try
        {
            if (open is not null)
            {
                await using var db = w.Builder.CreateContext();
                db.CellValues.Add(new CellValue(
                    new CellAddress(new PeriodKey(Key(1)), w.Doc.RowIds[0], w.Calculated[1]), w.Doc.TableDefId,
                    new CellValueData { ValueNumeric = Typed, IsCalculated = true }));
                await db.SaveChangesAsync();
            }

            using var app = new EcrApiFactory(sql);
            using var client = app.CreateClient();
            using (var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName = w.UserName, password = Password }))
            {
                Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
            }

            using (var answer = open is { } month
                       ? await client.GetAsync(new Uri($"/api/v1/documents/{w.Doc.DocumentId}/tables?periodKey={Key(month)}", UriKind.Relative))
                       : byPress
                       ? await client.PostAsJsonAsync(new Uri($"/api/v1/documents/{w.Doc.DocumentId}/recalculate", UriKind.Relative), new { periodKey = Key(1) })
                       : await TypeAsync(w, client))
            {
                Assert.True(answer.IsSuccessStatusCode, $"{(int)answer.StatusCode}: {await answer.Content.ReadAsStringAsync()}\n{app.ErrorsText}");
            }

            await QuietAsync(w);
            var numbers = await NumbersAsync(w);
            return (numbers, $"{string.Join(", ", numbers.OrderBy(n => n.Key).Select(n => $"{n.Key}={n.Value?.ToString(CultureInfo.InvariantCulture)}"))}\n{app.ErrorsText}");
        }
        finally
        {
            await using var db = w.Builder.CreateContext();
            await YearLayoutCleanup.ResetAsync(db, [w.Doc.TemplateVersionId]);
        }
    }

    private static int Key(int month) => (Year * 100) + month;

    private async Task<World> ArrangeAsync(Formulas formulas, bool typed, int? approved)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var ownTables = formulas == Formulas.OwnTables;
        var doc = await builder.BuildAsync(
            Key(1), columnCount: 2, rowCount: 1, rowMode: TableRowMode.Mixed,
            layoutKind: ownTables ? TableLayoutKind.PerPeriodInstance : TableLayoutKind.MonthsInColumns, monthColumns: ownTables ? 0 : 12);
        var inputId = ownTables ? doc.ColumnDefIds[1] : doc.MonthColumnDefIds[0];
        await using var db = builder.CreateContext();
        db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
        for (var m = 1; m <= 12; m++)
        {
            var key = Key(m);
            var period = m == 1
                ? await db.Periods.SingleAsync(p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == key)
                : db.Periods.Add(new Period(
                    doc.ProjectId, new PeriodKey(key), (byte)m, new DateOnly(Year, m, 1), new DateOnly(Year, m, DateTime.DaysInMonth(Year, m)))).Entity;
            period.AdvanceTo(PeriodState.Open, Now);
        }

        if (!await db.ProjectTemplateVersions.AnyAsync(v => v.ProjectId == doc.ProjectId))
        {
            db.ProjectTemplateVersions.Add(new ProjectTemplateVersion(doc.ProjectId, doc.TemplateId, Key(1), doc.TemplateVersionId));
        }

        var userName = $"nev_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(EcrCode.Create($"NEV{Guid.NewGuid():N}"[..14]), new LocalizedText(new Dictionary<string, string> { ["en"] = "New year" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.RolePermissions.Add(new RolePermission(role.Id, "Calculation.Recalculate"));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, GrantLevel.Submit));
        if (typed)
        {
            db.CellValues.Add(new CellValue(
                new CellAddress(new PeriodKey(Key(1)), doc.RowIds[0], inputId), doc.TableDefId, new CellValueData { ValueNumeric = Typed }));
        }

        await db.SaveChangesAsync();

        var input = await db.ColumnDefs.AsNoTracking().Where(c => c.Id == inputId).Select(c => c.Code).SingleAsync();
        var calculated = new int[13];
        // A press wakes the readers of what it changes, and it changes formulas: February reads one of January then, and the input after an edit.
        for (var m = typed ? 1 : 2; ownTables && m <= 3; m++)
        {
            var column = new ColumnDef(
                doc.TableDefId, EcrCode.Create($"CM{m}"), new LocalizedText(new Dictionary<string, string> { ["en"] = $"CM{m}" }), 100 + m, CellDataType.Formula);
            db.ColumnDefs.Add(column);
            await db.SaveChangesAsync();
            calculated[m] = column.Id;
            var (text, readId) = m switch
            {
                1 => ($"[{input}]", inputId),
                2 when typed => ("[Period:-1].[CM1] * 2", calculated[1]),
                2 => ($"[Period:-1].[{input}] * 2", inputId),
                _ => ("[Period:-1].[CM2] * 3", calculated[2]),
            };
            var formula = new FormulaDef(
                doc.TableDefId, FormulaScope.Column, text, ExpressionDialect.Template);
            formula.AssignColumn(column.Id);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync();
            db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                formula.Id, dependsOnKind: m == 1 ? (byte)0 : (byte)3, doc.TableDefId, rowKey: null, readId, filterJson: null,
                periodOffset: m == 1 ? null : (short)-1, sortOrder: 0));
            await db.SaveChangesAsync();
        }

        for (var m = 1; !ownTables && m <= 12; m++)
        {
            var column = new ColumnDef(
                doc.TableDefId, EcrCode.Create($"CM{m}"), new LocalizedText(new Dictionary<string, string> { ["en"] = $"CM{m}" }), 100 + m, CellDataType.Formula);
            column.SetMonth(true, (byte)m);
            db.ColumnDefs.Add(column);
            await db.SaveChangesAsync();
            calculated[m] = column.Id;
            var from = formulas == Formulas.Chain ? m - 1 : 1;
            var formula = new FormulaDef(
                doc.TableDefId, FormulaScope.Column, m == 1 ? $"[{input}]" : $"[CM{from}] * 2", ExpressionDialect.Template);
            formula.AssignColumn(column.Id);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync();
            db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                formula.Id, dependsOnKind: 0, doc.TableDefId, rowKey: null, m == 1 ? doc.MonthColumnDefIds[0] : calculated[from],
                filterJson: null, periodOffset: null, sortOrder: 0));
            await db.SaveChangesAsync();
        }

        if (approved is { } month)
        {
            // An approved month has been opened.
            await builder.AddPeriodInstanceAsync(doc, new PeriodKey(Key(month)));
            await using var transaction = await db.Database.BeginTransactionAsync();
            var state = new ApprovalState(doc.DocumentId, doc.SheetDefId, Key(month));
            state.Submit(userId: 1, DateTime.UtcNow);
            state.Approve(1, DateTime.UtcNow);
            var content = await new ApprovedContentStore(db).CaptureAsync(doc.SheetDefId, CancellationToken.None);
            state.HoldApprovedContent(content.BindingSetId, content.RowMark);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        if (!ownTables)
        {
            await db.TemplateVersions.Where(v => v.Id == doc.TemplateVersionId)
                .ExecuteUpdateAsync(u => u.SetProperty(v => v.Layout, TemplateLayout.YearWithMonthColumns));
        }

        var rowKey = await db.TableRows.AsNoTracking().Where(r => r.Id == doc.RowIds[0]).Select(r => r.RowKeyValue).SingleAsync();
        return new World(builder, doc, userName, rowKey, input, calculated);
    }

    private static async Task<HttpResponseMessage> TypeAsync(World w, HttpClient client)
    {
        var slice = await client.GetStringAsync(new Uri($"/api/v1/documents/{w.Doc.DocumentId}/tables/{w.Doc.TableInstanceId}", UriKind.Relative));
        using var parsed = JsonDocument.Parse(slice);
        var version = parsed.RootElement.GetProperty("rows").EnumerateArray()
            .First(r => r.GetProperty("rowKey").GetString() == w.RowKey).GetProperty("rowVersion").GetString()!;
        return await client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{w.Doc.DocumentId}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = w.Doc.TableInstanceId,
                periodKey = Key(1),
                origin = "UserEdit",
                rows = new[]
                {
                    new
                    {
                        rowKey = w.RowKey,
                        baseVersion = version,
                        cells = new[]
                        {
                            new
                            {
                                columnCode = w.InputCode,
                                value = (object)Typed.ToString(CultureInfo.InvariantCulture),
                                expected = SeenCell.Of(slice, w.RowKey, w.InputCode),
                            },
                        },
                    },
                },
            });
    }

    private static async Task QuietAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        var quiet = 0;
        for (var i = 0; i < 900 && quiet < 25; i++)
        {
            await Task.Delay(200);
            quiet = (await DocumentJobs.OpenAsync(db, w.Doc.DocumentId)).Count == 0 ? quiet + 1 : 0;
        }

        Assert.True(quiet >= 25, "The jobs of the document do not end.");
    }

    /// <summary>The number of each month in its own month.</summary>
    private static async Task<Dictionary<int, decimal?>> NumbersAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        var cells = await (
                from cell in db.CellValues.AsNoTracking()
                join row in db.TableRows.AsNoTracking() on new { P = cell.PeriodKeyValue, R = cell.TableRowId } equals new { P = row.PeriodKeyValue, R = row.Id }
                join instance in db.TableInstances.AsNoTracking() on new { P = row.PeriodKeyValue, I = row.TableInstanceId } equals new { P = instance.PeriodKeyValue, I = instance.Id }
                where instance.DocumentId == w.Doc.DocumentId && cell.IsCalculated
                select new { cell.ColumnDefId, Month = cell.PeriodKeyValue % 100, cell.ValueNumeric })
            .ToListAsync();
        return cells.Where(c => w.Calculated[c.Month] == c.ColumnDefId).ToDictionary(c => c.Month, c => c.ValueNumeric);
    }
}
