// tests/Ecr.Api.Tests/Integration/DocumentCardSameAnswerApiTests.cs
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests.Integration;

/// <summary>
/// perf-doc-card: the document card works its staleness out once. The old card asked the store first and only for a "stale" asked the
/// state of the months (<see cref="OldCardAsync"/>, kept here); the new one asks the months at once. Both must say the same, and what
/// the data say, for open, closed and reopened months, the month and the year layout, with and without late edits.
/// </summary>
/// <remarks>
/// Mutation: let the card start with "not stale" (<c>ResultsStale = false</c> in <c>GetDocumentHandler</c>), or drop the filter
/// <c>Recalculable</c>: red.
/// </remarks>
[Collection("SqlServer")]
public sealed class DocumentCardSameAnswerApiTests(SqlServerFixture sql)
{
    private const string Password = "Card-Same-Answer-2026!";
    private const int Anchor = 202601;
    private static readonly DateTime RunAt = new(2026, 9, 20, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>State of the months of the document.</summary>
    public enum Months
    {
        /// <summary>Open.</summary>
        Open,

        /// <summary>Closed, the window of the project is not open: nothing can be recalculated.</summary>
        Closed,

        /// <summary>Closed and reopened for this document.</summary>
        Reopened,

        /// <summary>Closed, inside the window of the project.</summary>
        ClosedInWindow,
    }

    /// <summary>What changed after the run.</summary>
    public enum Change
    {
        /// <summary>Nothing.</summary>
        None,

        /// <summary>A late edit of the month of the card.</summary>
        LateEdit,

        /// <summary>Late edits of another month of the year only.</summary>
        AnotherMonth,

        /// <summary>A registry that the methodology reads.</summary>
        Registry,
    }

    /// <summary>All forms.</summary>
    public static TheoryData<bool, bool> Layouts() => new() { { false, false }, { true, false }, { false, true }, { true, true } };

    /// <summary>One theory row is one layout and reader; the forms inside share the application.</summary>
    /// <param name="year">Year layout.</param>
    /// <param name="partial">A table is hidden from the reader.</param>
    [Theory]
    [MemberData(nameof(Layouts))]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-doc-card")]
    public async Task The_card_says_the_same_as_before(bool year, bool partial)
    {
        // All documents first: the application remembers the layout of the template versions, and the layout is set here by SQL.
        var forms = new List<(Months Months, Change Change, TestDocument Document, string UserName, int UserId)>();
        try
        {
            foreach (var months in Enum.GetValues<Months>())
            {
                foreach (var change in Enum.GetValues<Change>())
                {
                    var (document, userName, userId) = await ArrangeAsync(year, partial, months, change);
                    forms.Add((months, change, document, userName, userId));
                }
            }

            using var app = new EcrApiFactory(sql);
            foreach (var form in forms)
            {
                await SameAsync(app, form.Document, form.UserName, form.UserId, year, partial, form.Months, form.Change);
            }
        }
        finally
        {
            foreach (var form in forms)
            {
                await ReleaseAsync(form.Document);
            }
        }
    }

    private static async Task SameAsync(
        EcrApiFactory app, TestDocument document, string userName, int userId, bool year, bool partial, Months months, Change change)
    {
        var because = $"{(year ? "year" : "month")}, {(partial ? "partial" : "full")}, {months}, {change}";
        using var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        using var card = JsonDocument.Parse(await client.GetStringAsync(new Uri(
            string.Create(CultureInfo.InvariantCulture, $"/api/v1/documents/{document.DocumentId}?periodKey={Anchor}"), UriKind.Relative)));
        var now = new Card(
            card.RootElement.GetProperty("hasLateEdits").GetBoolean(),
            Bool(card.RootElement.GetProperty("resultsStale")),
            Moment(card.RootElement.GetProperty("resultsStaleSince")),
            card.RootElement.GetProperty("resultsStaleUndetermined").ValueKind != JsonValueKind.Null);

        var before = await OldCardAsync(app, document, userId, year, partial);
        Assert.True(before == now, $"{because}: {before} / {now}");

        // And what the data say. The late edits lie in a column of the visible table, so the partial reader has the mark too.
        var stale = months != Months.Closed && change switch
        {
            Change.None => false,
            Change.AnotherMonth => year,
            _ => true,
        };
        Assert.True(now.Late == (change is Change.LateEdit or Change.Registry), because + ": late edits " + now);
        Assert.True(now.Stale == (partial ? null : stale), because + ": stale " + now);
        Assert.True(now.Undetermined == partial, because + ": undetermined " + now);
    }

    /// <summary>
    /// The card before perf-doc-card: the staleness of the store; hidden parts make it "not determined"; only a "stale" is asked again, by
    /// the state of the months. The mark of late edits by the old text with <c>DISTINCT</c>.
    /// </summary>
    private static async Task<Card> OldCardAsync(EcrApiFactory app, TestDocument document, int userId, bool year, bool partial)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();
        var columns = await db.Database.SqlQuery<int>($"""
            SELECT DISTINCT c.ColumnDefId AS Value
              FROM aud.CellChange AS c
             WHERE c.IsLateEdit = 1 AND c.PeriodKey = {Anchor} AND c.DocumentId = {document.DocumentId}
            """).ToListAsync();
        var found = await scope.ServiceProvider.GetRequiredService<IDocumentStore>()
            .FindAsync(document.DocumentId, new PeriodKeyFilter(Anchor), CancellationToken.None);
        Assert.NotNull(found!.ResultsStale);
        if (partial)
        {
            return new Card(columns.Count > 0, null, null, true);
        }

        if (found.ResultsStale == false)
        {
            return new Card(columns.Count > 0, false, null, false);
        }

        var viewer = await scope.ServiceProvider.GetRequiredService<IAccessDecisionService>().BuildProfileAsync(userId, CancellationToken.None);
        var recalculable = (await scope.ServiceProvider.GetRequiredService<SheetMonthState>()
                .CalcStaleMonthsAsync(document.DocumentId, Anchor, year ? Anchor / 100 : null, viewer.AdministersAll, CancellationToken.None, viewer))
            .Where(m => m.Recalculable)
            .ToList();
        return new Card(columns.Count > 0, recalculable.Count > 0, recalculable.Count > 0 ? recalculable.Min(m => m.Since) : null, false);
    }

    private static bool? Bool(JsonElement value) => value.ValueKind == JsonValueKind.Null ? null : value.GetBoolean();

    private static DateTime? Moment(JsonElement value) => value.ValueKind == JsonValueKind.Null ? null : value.GetDateTime();

    private async Task<(TestDocument Document, string UserName, int UserId)> ArrangeAsync(bool year, bool partial, Months months, Change change)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(periodKey: Anchor);
        var hidden = await builder.AddTableAsync(document, TableLayoutKind.PerPeriodInstance, monthColumns: 0);
        await builder.AddPeriodAsync(document, new PeriodKey(Anchor + 1));
        await using var db = builder.CreateContext();
        if (year)
        {
            await db.Database.ExecuteSqlAsync(
                $"UPDATE cfg.TemplateVersion SET Layout = {(int)TemplateLayout.YearWithMonthColumns} WHERE Id = {document.TemplateVersionId};");
        }

        if (months == Months.ClosedInWindow)
        {
            await db.Database.ExecuteSqlAsync(
                $"UPDATE doc.Project SET Status = {(int)ProjectStatus.Active}, WindowOffsetDays = {Project.MaxWindowOffsetDays} WHERE Id = {document.ProjectId};");
        }

        foreach (var period in await db.Periods.Where(p => p.ProjectId == document.ProjectId).ToListAsync())
        {
            period.AdvanceTo(PeriodState.Open, DateTime.UtcNow);
            if (months != Months.Open)
            {
                period.AdvanceTo(PeriodState.Closed, DateTime.UtcNow);
            }

            if (months == Months.Reopened)
            {
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO doc.DocumentPeriodReopen (DocumentId, PeriodKey, OpenUntil, Reason, OpenedByUserId, OpenedAt)
                    VALUES ({document.DocumentId}, {period.PeriodKeyValue}, DATEADD(day, 1, SYSUTCDATETIME()), N'test', 1, SYSUTCDATETIME());
                    """);
            }
        }

        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "n" });
        var registry = new RegistryDef(EcrCode.Create($"CR{tag}"), name, isTemporal: false);
        registry.MarkDataChanged(change == Change.Registry ? RunAt.AddHours(1) : RunAt.AddHours(-1));
        db.RegistryDefs.Add(registry);
        var methodology = new Methodology(EcrCode.Create($"CM_{tag}"), name);
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, RunAt);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(version.Id, "F1", registry.Id, "X"));
        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        foreach (var month in new[] { Anchor, Anchor + 1 })
        {
            var run = new CalculationRun(document.ProjectId, month, triggeredByUserId: null, RunAt, document.DocumentId);
            run.Complete("Succeeded", RunAt.AddMinutes(1), "{}", errorMessage: null);
            run.MakeCurrent();
            db.CalculationRuns.Add(run);
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO calc.CalculationResult
                    (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId)
                VALUES (NEXT VALUE FOR calc.CalculationResultSeq, {run.Id}, {version.Id},
                        {month}, {document.DocumentId}, N'row-1', N'E_CO2', CAST(1 AS decimal(34,16)), {unitId})
                """);
        }

        // Registry: late edits BEFORE the run - the mark is there, and the edits are not what makes the results stale.
        var (editMonth, editAt) = change switch
        {
            Change.LateEdit => (Anchor, RunAt.AddHours(2)),
            Change.AnotherMonth => (Anchor + 1, RunAt.AddHours(3)),
            Change.Registry => (Anchor, RunAt.AddHours(-3)),
            _ => (0, RunAt),
        };
        if (editMonth != 0)
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.CellChange
                    (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit)
                SELECT TOP (20) {editAt}, {editMonth}, {document.DocumentId}, {document.RowIds[0]}, N'R1', {document.ColumnDefIds[0]},
                       N'1', N'2', 1, N'UserEdit', 1
                  FROM sys.all_objects;
                """);
        }

        var userName = $"csa_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(EcrCode.Create($"CSA_{Guid.NewGuid():N}"), name);
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, document.ProjectId, GrantLevel.Write));
        if (partial)
        {
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Table, hidden.TableDefId, GrantLevel.Read, isDeny: true));
        }

        await db.SaveChangesAsync();
        return (document, userName, user.Id);
    }

    /// <summary>The collection shares one database: the runs and the active project of the form do not stay for other tests.</summary>
    private async Task ReleaseAsync(TestDocument document)
    {
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE ProjectId = {document.ProjectId} AND Status = N'Current';");
        await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.Project SET Status = {(int)ProjectStatus.Draft}, WindowOffsetDays = NULL WHERE Id = {document.ProjectId} AND Status = {(int)ProjectStatus.Active};");
    }

    private sealed record Card(bool Late, bool? Stale, DateTime? Since, bool Undetermined);
}
