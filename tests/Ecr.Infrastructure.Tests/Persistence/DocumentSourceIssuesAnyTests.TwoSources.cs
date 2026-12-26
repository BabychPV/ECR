// tests/Ecr.Infrastructure.Tests/Persistence/DocumentSourceIssuesAnyTests.TwoSources.cs
using Ecr.Application.Calculations.Dto;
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
    /// The sheet of the first source was approved before both changes, the sheet of the second one between them. One row
    /// stands for both sources and names the sheets of both; the panel shows its parts.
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
        var w = await ArrangeTwoSourcesAsync(otherApprovedAt: Approved.AddHours(3));
        await ChangeAsync(w.Any.World.Source.DocumentId, w.Any.BoundColumnId, Approved.AddHours(2));
        await ChangeAsync(w.SecondSourceId, w.SecondColumnId, Approved.AddHours(4));

        var issue = Assert.Single(await PanelAsync(w, deniedSheet: w.Any.World.Land.SheetDefId));
        Assert.Equal(["Other sheet"], issue.ApprovedSheets!.Select(s => s.Values["en"]));
        Assert.Equal(w.SecondSourceId, issue.SourceDocumentId);
        Assert.Equal((Approved.AddHours(3), Approved.AddHours(4)), (issue.ApprovedAt!.Value, issue.SourceChangedAt!.Value));
    }

    /// <summary>
    /// Each changed source is a row with its own sheet. A source the reader may not open does not hide the one he may open: its row has no
    /// name.
    /// </summary>
    /// <remarks>Red before the repair: one row, about the first source only.</remarks>
    [Theory]
    [Trait("Requirement", "sweep-B-1")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Each_changed_source_of_a_month_is_a_row_of_the_panel(bool firstSourceIsClosed)
    {
        var w = await ArrangeTwoSourcesAsync(otherApprovedAt: Approved.AddHours(3));
        var first = w.Any.World.Source.DocumentId;
        await ChangeAsync(first, w.Any.BoundColumnId, Approved.AddHours(2));
        await ChangeAsync(w.SecondSourceId, w.SecondColumnId, Approved.AddHours(4));
        await using var db = sql.CreateContext();
        var firstSheet = (await db.SheetDefs.AsNoTracking().SingleAsync(s => s.Id == w.Any.World.Land.SheetDefId)).NameL10n.Values["en"];

        var issues = await PanelAsync(w, closedSource: firstSourceIsClosed ? first : null);

        Assert.Equal(
            new (long?, string, DateTime?)[]
            {
                (firstSourceIsClosed ? (long?)null : first, firstSheet, Approved),
                (w.SecondSourceId, "Other sheet", Approved.AddHours(3)),
            }.OrderBy(x => x.Item2, StringComparer.Ordinal),
            issues.Select(i => (i.SourceDocumentId, Assert.Single(i.ApprovedSheets!).Values["en"], i.ApprovedAt))
                .OrderBy(x => x.Item2, StringComparer.Ordinal));
    }

    /// <summary>
    /// The whole month is approved. One source changed under a sheet that was calculated apart, the other one, which must be approved, was
    /// reopened, and that concerns the month. The panel shows only the other sheet: its row is about the second source.
    /// </summary>
    /// <remarks>Red before the repair: the sheets of the first source are not known then, and the row names that source.</remarks>
    [Fact]
    [Trait("Requirement", "sweep-B-1")]
    public async Task A_row_about_the_month_does_not_hide_which_sheets_the_other_source_is_about()
    {
        var w = await ArrangeTwoSourcesAsync(otherApprovedAt: Approved, DocumentSourceState.ApprovedOnly);
        await ChangeSourceRowAsync(w.Any);
        await RecordApartAsync(w.Any);
        Assert.Empty(await ListAsync(w.Any.World.Land.DocumentId));

        await ChangeSourceRowAsync(w.Any);
        await using (var db = sql.CreateContext())
        {
            var approval = await db.ApprovalStates.Where(s => s.DocumentId == w.SecondSourceId).Select(s => s.Id).SingleAsync();
            await SourceIssueWorld.ReopenAsync(sql, approval, Approved.AddHours(3));
        }

        var issue = Assert.Single(await PanelAsync(w, deniedSheet: w.Any.World.Land.SheetDefId));
        Assert.Equal(ISourceIssueReader.SourceChangedAfterApproval, issue.Kind);
        Assert.Null(issue.ApprovedSheets);
        Assert.Equal(w.SecondSourceId, issue.SourceDocumentId);
    }

    /// <summary>The rows of the panel for a reader of the project.</summary>
    /// <param name="w">The world.</param>
    /// <param name="deniedSheet">A sheet he does not see.</param>
    /// <param name="closedSource">A source document he may not open.</param>
    private async Task<IReadOnlyList<SourceIssueDto>> PanelAsync(TwoSources w, int? deniedSheet = null, long? closedSource = null)
    {
        const int userId = 9;
        var land = w.Any.World.Land;
        await using var db = sql.CreateContext();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var snapshot = await new MetadataCache(memory, db).GetAsync(land.TemplateVersionId, CancellationToken.None);
        var reader = new AccessBuilder { UserId = userId }
            .Permission(GetCalculationIssuesHandler.Permission)
            .Grant(ResourceKind.Project, land.ProjectId, GrantLevel.Read);
        var profile = (deniedSheet is { } denied ? reader.Deny(ResourceKind.Sheet, denied) : reader).Build();
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(userId, Arg.Any<CancellationToken>()).Returns(profile);
        access.CanReadDocumentAsync(profile, Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.CanReadDocumentsAsync(profile, Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<long>>().ToDictionary(
                id => id, id => id == closedSource ? EditDecision.Deny(EditDenyReason.NoGrant) : EditDecision.Allow()));
        access.ReadScopeAsync(profile, land.DocumentId, Arg.Any<CancellationToken>())
            .Returns(DocumentReadScope.For(profile, land.ProjectId, snapshot));
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(userId);
        var issues = Substitute.For<ICalculationIssueStore>();
        issues.ListAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<long?>(), Arg.Any<CancellationToken>()).Returns([]);

        return (await new GetCalculationIssuesHandler(
                issues, access, user, sourceIssues: new DocumentSourceMonthGate(db, DependencyGraphTestKit.Provider(db)))
            .HandleAsync(land.DocumentId, March, null, CancellationToken.None)).SourceIssues!;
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

    /// <summary>
    /// The month is calculated from both sources; the sheet of the first one is approved, the other one at the given moment. When the
    /// second source must be approved, it is, and there is no open sheet: only a month that is approved as a whole is compared with it.
    /// </summary>
    private async Task<TwoSources> ArrangeTwoSourcesAsync(DateTime otherApprovedAt, DocumentSourceState secondState = DocumentSourceState.Any)
    {
        SourceIssueWorld.World? second = null;
        var (otherSheet, otherTable) = (0, 0);
        var any = await ArrangeAsync(async (db, land, code) =>
        {
            // Created after the first source: the links of a document go by the id of the source template.
            second = await SourceIssueWorld.ArrangeAsync(sql, secondState);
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
        if (secondState == DocumentSourceState.Any)
        {
            await OpenSheetBesideAsync(any);
        }
        else
        {
            await SourceIssueWorld.AddStateAsync(
                sql, second.Source.DocumentId, second.Source.SheetDefId, March, Approved.AddHours(-2), Approved.AddHours(-1));
        }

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
