// tests/Ecr.Infrastructure.Tests/Persistence/DocumentSourceIssuesAnyTests.TwoSources.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// A document with two source documents, each read by a formula of its own sheet, and a third sheet still open, so that every sheet is
/// judged by itself.
/// </summary>
public sealed partial class DocumentSourceIssuesAnyTests
{
    /// <remarks>Red before the repair: both sheets are named, the one that reads only the other source too.</remarks>
    [Fact]
    [Trait("Requirement", "sweep-B-1")]
    public async Task Only_the_sheet_that_reads_the_changed_source_is_named()
    {
        var w = await ArrangeTwoSourcesAsync(otherApprovedAt: Approved);

        await ChangeAsync(w.Any.World.Source.DocumentId, w.Any.BoundColumnId, Approved.AddHours(2));

        await AssertNamedAsync(w, w.Any.World.Land.SheetDefId);
    }

    /// <summary>
    /// The sheet of the first source was approved before both changes, the sheet of the second one between them. One row of the panel
    /// stands for both sources and names the sheets of both.
    /// </summary>
    /// <remarks>Red before the repair: only the sheet found for the first source is named.</remarks>
    [Fact]
    [Trait("Requirement", "sweep-B-1")]
    public async Task Two_changed_sources_of_a_month_name_the_sheets_of_both()
    {
        var w = await ArrangeTwoSourcesAsync(otherApprovedAt: Approved.AddHours(3));

        await ChangeAsync(w.Any.World.Source.DocumentId, w.Any.BoundColumnId, Approved.AddHours(2));
        await ChangeAsync(w.SecondSourceId, w.SecondColumnId, Approved.AddHours(4));

        await AssertNamedAsync(w, w.Any.World.Land.SheetDefId, w.OtherSheetId);
    }

    /// <summary>The panel shows one sheet of the two: its row is about the source and the approval of that sheet.</summary>
    /// <remarks>Red before the repair: the row names the first source, which that sheet does not read.</remarks>
    [Fact]
    [Trait("Requirement", "sweep-B-1")]
    public async Task A_row_names_the_source_that_its_sheets_read()
    {
        const int userId = 9;
        var w = await ArrangeTwoSourcesAsync(otherApprovedAt: Approved.AddHours(3));
        await ChangeAsync(w.Any.World.Source.DocumentId, w.Any.BoundColumnId, Approved.AddHours(2));
        await ChangeAsync(w.SecondSourceId, w.SecondColumnId, Approved.AddHours(4));
        var land = w.Any.World.Land;

        await using var db = sql.CreateContext();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var snapshot = await new MetadataCache(memory, db).GetAsync(land.TemplateVersionId, CancellationToken.None);
        var profile = new AccessBuilder { UserId = userId }
            .Permission(GetCalculationIssuesHandler.Permission)
            .Grant(ResourceKind.Project, land.ProjectId, GrantLevel.Read)
            .Deny(ResourceKind.Sheet, land.SheetDefId)
            .Build();
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(userId, Arg.Any<CancellationToken>()).Returns(profile);
        access.CanReadDocumentAsync(profile, Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.CanReadDocumentsAsync(profile, Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<long>>().ToDictionary(id => id, _ => EditDecision.Allow()));
        access.ReadScopeAsync(profile, land.DocumentId, Arg.Any<CancellationToken>())
            .Returns(DocumentReadScope.For(profile, land.ProjectId, snapshot));
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(userId);
        var issues = Substitute.For<ICalculationIssueStore>();
        issues.ListAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<long?>(), Arg.Any<CancellationToken>()).Returns([]);

        var result = await new GetCalculationIssuesHandler(
                issues, access, user, sourceIssues: new DocumentSourceMonthGate(db, DependencyGraphTestKit.Provider(db)))
            .HandleAsync(land.DocumentId, March, null, CancellationToken.None);

        var issue = Assert.Single(result.SourceIssues!);
        Assert.Equal(["Other sheet"], issue.ApprovedSheets!.Select(s => s.Values["en"]));
        Assert.Equal(w.SecondSourceId, issue.SourceDocumentId);
        Assert.Equal((Approved.AddHours(3), Approved.AddHours(4)), (issue.ApprovedAt!.Value, issue.SourceChangedAt!.Value));
    }

    /// <summary>One row, approved at the earliest of its sheets; the panel and the document list are told the same sheets.</summary>
    private async Task AssertNamedAsync(TwoSources w, params int[] sheets)
    {
        var land = w.Any.World.Land.DocumentId;
        var issue = Assert.Single(await ListAsync(land));
        Assert.Equal((March, (DateTime?)Approved), (issue.PeriodKey, issue.ApprovedAt));
        Assert.Equal(sheets.Order(), issue.ApprovedSheets!.Select(s => s.SheetDefId).Order());

        await using var db = sql.CreateContext();
        var listed = await new DocumentSourceMonthGate(db, DependencyGraphTestKit.Provider(db))
            .ListSourceChangedPeriodsAsync(Asked([land]), CancellationToken.None);
        Assert.Equal(sheets.Order(), Assert.Single(listed[land]).ApprovedSheetIds!.Order());
    }

    private sealed record TwoSources(AnyWorld Any, long SecondSourceId, int SecondColumnId, int OtherSheetId);

    /// <summary>The month is calculated from both sources; the sheet of the first one is approved, the other one at the given moment.</summary>
    private async Task<TwoSources> ArrangeTwoSourcesAsync(DateTime otherApprovedAt)
    {
        SourceIssueWorld.World? second = null;
        var (otherSheet, otherTable) = (0, 0);
        var any = await ArrangeAsync(async (db, land, code) =>
        {
            // Created after the first source: the links of a document go by the id of the source template.
            second = await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.Any);
            otherSheet = (await AddAsync(db, new SheetDef(land.TemplateVersionId, EcrCode.Create("SHEET_OTHER"), Text("Other sheet"), 3))).Id;
            otherTable = (await AddAsync(db, new TableDef(
                otherSheet, EcrCode.Create("OTHER_TABLE"), Text("Other table"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed))).Id;
            var column = await AddAsync(db, new ColumnDef(otherTable, EcrCode.Create("VALUE"), Text("Value"), 1, CellDataType.Decimal));

            await AddReadingAsync(db, land.TableDefId, land.ColumnDefIds[1], code);
            await AddReadingAsync(
                db, otherTable, column.Id, await db.Templates.Where(t => t.Id == second.SourceTemplateId).Select(t => t.Code).SingleAsync());
            (await db.TemplateVersions.SingleAsync(v => v.Id == land.TemplateVersionId)).Publish(1, Approved);
            await db.SaveChangesAsync();
        });

        var land = any.World.Land;
        await Jobs.SourceDependencyWorld.MoveAsync(sql, second!.Source.DocumentId, land.ProjectId);
        int secondColumn;
        await using (var db = sql.CreateContext())
        {
            secondColumn = await (
                    from t in db.TableDefs
                    where t.SheetDefId == second.Source.SheetDefId && t.Code == "FG_Internal"
                    join c in db.ColumnDefs on t.Id equals c.TableDefId
                    select c.Id)
                .FirstAsync();
            var instance = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
            db.TableInstances.Add(new TableInstance(new PeriodKey(March), instance, land.DocumentId, otherTable, Approved));
            await db.SaveChangesAsync();
        }

        await ApproveLandAsync(any);
        await SourceIssueWorld.AddStateAsync(sql, land.DocumentId, otherSheet, March, Approved.AddHours(-1), otherApprovedAt);
        await OpenSheetBesideAsync(any);
        Assert.Empty(await ListAsync(land.DocumentId));
        return new TwoSources(any, second.Source.DocumentId, secondColumn, otherSheet);
    }

    /// <summary>A formula of the column that reads the source, with the edge a publication writes.</summary>
    private static async Task AddReadingAsync(EcrDbContext db, int tableDefId, int columnDefId, string sourceCode)
    {
        var formula = new FormulaDef(
            tableDefId, FormulaScope.Column, $"DOCVALUE('{sourceCode}', 'FG_Internal', 'Density20')", ExpressionDialect.Template);
        formula.AssignColumn(columnDefId);
        await AddAsync(db, formula);
        var edge = FormulaDependency.ForFormula(formula.Id, FormulaDependency.SourceDocumentKind, null, sourceCode, null, null, null, 0);
        edge.BindSourceTemplate(await db.Templates.Where(t => t.Code == sourceCode).Select(t => t.Id).SingleAsync());
        await AddAsync(db, edge);
    }

    private static async Task<T> AddAsync<T>(EcrDbContext db, T entity)
        where T : class
    {
        db.Add(entity);
        await db.SaveChangesAsync();
        return entity;
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
