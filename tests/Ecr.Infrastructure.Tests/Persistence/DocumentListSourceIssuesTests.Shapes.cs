using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>The number of the list equals the panel in the shapes a project may have, and after its source document is deleted.</summary>
public sealed partial class DocumentListSourceIssuesTests
{
    /// <summary>The source is deleted as a draft: before it is not approved, afterwards there is none; an old check changes nothing.</summary>
    [Fact]
    [Trait("AC", "AC-D")]
    public async Task Deleting_the_source_document_keeps_the_number_equal_to_the_panel()
    {
        var w = await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.ApprovedOnly);
        await CheckedAsync(w.Land);
        await AssertListEqualsPanelAsync(w.Land, ISourceIssueReader.SourceMonthNotApproved);

        await using (var db = sql.CreateContext())
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await new DocumentDeletionStore(db).DeleteAsync(w.Source.DocumentId, CancellationToken.None);
            await tx.CommitAsync();
        }

        await AssertListEqualsPanelAsync(w.Land, ISourceIssueReader.SourceProjectMissing);
    }

    /// <summary>Two templates in one project: only the document whose template reads the source has the issue.</summary>
    [Fact]
    [Trait("AC", "AC-U")]
    public async Task A_document_of_another_template_of_the_project_is_not_counted()
    {
        var w = await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.ApprovedOnly);
        var other = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: March);
        await Jobs.SourceDependencyWorld.MoveAsync(sql, other.DocumentId, w.Land.ProjectId);
        other = other with { ProjectId = w.Land.ProjectId };
        await CheckedAsync(w.Land);
        await CheckedAsync(other);

        await AssertListEqualsPanelAsync(w.Land, ISourceIssueReader.SourceMonthNotApproved);
        Assert.Empty(await PanelAsync(other));
        Assert.Equal((0, false, 1), await RowAsync(other, year: false));
        Assert.Equal((0, false, 1), await RowAsync(other, year: true));
    }

    /// <summary>A sheet with a copy, one of the two approved: the month still waits for its source, and it is one issue, not two.</summary>
    [Fact]
    [Trait("AC", "AC-U")]
    public async Task A_copy_of_a_sheet_does_not_count_the_issue_twice()
    {
        var w = await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.ApprovedOnly);
        await SourceIssueWorld.AddStateAsync(sql, w.Land.DocumentId, w.Land.SheetDefId, March, T0);
        await SourceIssueWorld.AddCopyStateAsync(sql, w.Land.DocumentId, w.Land.SheetDefId, March, T0, approvedAt: T0);

        await AssertListEqualsPanelAsync(w.Land, ISourceIssueReader.SourceMonthNotApproved);
    }

    /// <summary>A project of quarters: the period is a quarter, and the list and the panel read the same months of the source.</summary>
    [Fact]
    [Trait("AC", "AC-U")]
    public async Task A_quarter_is_counted_as_the_panel_shows_it()
    {
        var w = await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.ApprovedOnly);
        await using (var db = sql.CreateContext())
        {
            await db.Projects.Where(p => p.Id == w.Land.ProjectId).ExecuteUpdateAsync(u => u.SetProperty(p => p.PeriodKind, PeriodKind.Quarterly));
        }

        await AssertListEqualsPanelAsync(w.Land, ISourceIssueReader.SourceMonthNotApproved);
    }

    private async Task CheckedAsync(TestDocument document)
    {
        await using var db = sql.CreateContext();
        db.ValidationResults.Add(new ValidationResult(document.DocumentId, March, T0, 0, 0, 0, "[]"));
        await db.SaveChangesAsync();
    }

    /// <summary>The row and the counter, for the period and for the year, say what the panel lists; the panel lists only this kind.</summary>
    private async Task AssertListEqualsPanelAsync(TestDocument document, string kind)
    {
        var panel = await PanelAsync(document);
        Assert.NotEmpty(panel);
        Assert.All(panel, found => Assert.Equal(kind, found));
        Assert.Equal((panel.Count, false, 1), await RowAsync(document, year: false));
        Assert.Equal((panel.Count, false, 1), await RowAsync(document, year: true));
    }
}
