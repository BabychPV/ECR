using Ecr.Application.Common;
using Ecr.Application.Documents.Discussions;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// A project stands on two versions of the template, and the messages of a table belong to months: the chat and its summary have those of the months whose
/// version shows the table.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait("Requirement", "ФВ-6.6")]
public sealed class TableChatOfEachMonthTests
{
    private const long DocumentId = 41;
    private const int UserId = 9;
    private const int Before = 202604;
    private const int Own = 202606;
    private const string Code = "T";

    private readonly TableDef _newer;
    private readonly TableDef _older;
    private readonly TableDef _other;
    private readonly TemplateVersionSnapshot _all;
    private readonly ITableDiscussionStore _store = Substitute.For<ITableDiscussionStore>();
    private IReadOnlyCollection<int>? _listed = [];
    private IReadOnlyCollection<int>? _counted;
    private (IReadOnlyCollection<string> Full, IReadOnlyDictionary<string, IReadOnlyCollection<int>> ByMonth) _summed;

    public TableChatOfEachMonthTests()
    {
        var newer = new TemplateBuilder { TemplateVersionId = 2 };
        _newer = newer.Table(newer.Sheet("SHEET"), Code);
        var older = new TemplateBuilder { TemplateVersionId = 1, NextId = 100 };
        var sheet = older.Sheet("SHEET");
        _older = older.Table(sheet, Code);
        _other = older.Table(sheet, "X");
        var today = newer.Build();
        _all = today with
        {
            Sheets = [.. today.Sheets, .. older.Build().Sheets],
            VersionsByMonth = [new TimelineEntry(202601, 1), new TimelineEntry(Own, 2)],
        };

        _store.DocumentPeriodsAsync(DocumentId, Arg.Any<CancellationToken>()).Returns([Before, Own]);
        _store.GetStateAsync(DocumentId, Arg.Any<TableChatKey>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new TableDiscussionStateRow(1, 1));
        _store.StateOfPeriodsAsync(
                DocumentId, Arg.Any<TableChatKey>(), Arg.Any<long>(), Arg.Do<IReadOnlyCollection<int>>(months => _counted = months), Arg.Any<CancellationToken>())
            .Returns(new TableDiscussionStateRow(1, 1));
        _store.ListAsync(
                DocumentId, Arg.Any<TableChatKey>(), Arg.Any<long>(), Arg.Any<long?>(), Arg.Any<long?>(), Arg.Any<int?>(),
                Arg.Do<IReadOnlyCollection<int>?>(months => _listed = months), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([]);
        _store.SummaryAsync(DocumentId, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<IReadOnlyDictionary<string, IReadOnlyCollection<int>>>(), UserId, Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _summed = (call.ArgAt<IReadOnlyCollection<string>>(1), call.ArgAt<IReadOnlyDictionary<string, IReadOnlyCollection<int>>>(2));
                return Task.FromResult<IReadOnlyList<TableDiscussionSummaryRow>>([]);
            });
    }

    /// <summary><c>null</c> - every month, asked without a list of them.</summary>
    [Theory]
    [InlineData("none", null)]
    [InlineData("other", null)]
    [InlineData("older", Own)]
    [InlineData("newer", Before)]
    public async Task The_chat_and_its_summary_have_the_months_where_the_table_is_shown(string closed, int? only)
    {
        var chat = Chat(closed);

        await chat.ListMessagesAsync(
            DocumentId, Code, before: null, after: null, limit: null, periodKey: null, ifNoneMatch: null, sheetCopyId: null, sheetCode: null, CancellationToken.None);
        await chat.GetSummaryAsync(DocumentId, CancellationToken.None);

        int[]? expected = only is { } month ? [month] : null;
        Assert.Equal(expected, _listed);
        Assert.Equal(expected, _counted);
        Assert.Equal(only is null, _summed.Full.Contains(Code));
        Assert.Equal(expected, _summed.ByMonth.GetValueOrDefault(Code));
    }

    /// <summary>The same numbers by chance: the page of other months is another page.</summary>
    [Fact]
    public async Task The_page_of_other_months_has_another_tag()
    {
        async Task<string> TagAsync(string closed)
            => (await Chat(closed).ListMessagesAsync(
                DocumentId, Code, before: null, after: null, limit: null, periodKey: null, ifNoneMatch: null, sheetCopyId: null, sheetCode: null,
                CancellationToken.None)).ETag;

        string[] tags = [await TagAsync("none"), await TagAsync("older"), await TagAsync("newer")];

        Assert.Equal(3, tags.Distinct().Count());
        Assert.Equal(tags[1], await TagAsync("older"));
    }

    private TableDiscussionQueries Chat(string closed)
    {
        var reader = new AccessBuilder { UserId = UserId }.Permission("Document.View").Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);
        if (closed != "none")
        {
            reader.Deny(ResourceKind.Table, closed switch { "older" => _older.Id, "newer" => _newer.Id, _ => _other.Id });
        }

        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(reader.Build());
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.DocumentProjectIdAsync(DocumentId, Arg.Any<CancellationToken>()).Returns((int?)AccessBuilder.ProjectId);
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(call => DocumentReadScope.For(call.Arg<AccessProfile>(), AccessBuilder.ProjectId, _all));
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        return new TableDiscussionQueries(
            access, user, _store, Substitute.For<IDocumentSheetCopyStore>(), Substitute.For<IEditAssignmentManagementStore>(), Substitute.For<IClock>());
    }
}
