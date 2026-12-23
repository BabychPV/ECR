// tests/Ecr.Application.Tests/Documents/GetCalculationIssuesEmptyMonthTests.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// land-gas-silent-zero, AC-8: <c>SourceMonthEmpty</c> у <c>sourceIssues</c> — рядки лише видимих читачеві таблиць, місяць лише
/// зі схованими рядками не називається; документ-джерело й потоки — лише тому, хто може відкрити джерело.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
public sealed class GetCalculationIssuesEmptyMonthTests
{
    private const long Document = 900;
    private const long Source = 77;
    private const int Period = 209911;

    [Fact]
    public async Task Видимий_рядок_з_джерелом_і_потоками_схований_рядок_не_витікає()
    {
        var f = Arrange(sourceVisible: true, visibleRow: true);

        var issue = Assert.Single((await f.HandleAsync(Document, Period, null, CancellationToken.None)).SourceIssues!);

        Assert.Equal((ISourceIssueReader.SourceMonthEmpty, 11, Period), (issue.Kind, issue.MonthNumber, issue.SourcePeriodKey));
        Assert.Equal((Source, "HSE400_PRJ", "HSE400-2099"), (issue.SourceDocumentId!.Value, issue.SourceProjectCode, issue.SourceDocumentKey));
        Assert.Equal(["FG_Internal"], issue.Streams!);
        var row = Assert.Single(issue.Rows!);
        Assert.Equal(("T1", "R-OPEN"), (row.TableCode, row.RowKey));
        Assert.Null(issue.SourceApprovedAt);
        Assert.Null(issue.ApprovedAt);
        Assert.Null(issue.SourceChangedAt);
    }

    [Fact]
    public async Task Без_доступу_до_джерела_немає_ні_документа_ні_потоків()
    {
        var result = await Arrange(sourceVisible: false, visibleRow: true).HandleAsync(Document, Period, null, CancellationToken.None);

        var issue = Assert.Single(result.SourceIssues!);
        Assert.Null(issue.SourceDocumentId);
        Assert.Null(issue.SourceProjectCode);
        Assert.Null(issue.SourceDocumentKey);
        Assert.Null(issue.Streams);
        Assert.Single(issue.Rows!);
        var text = System.Text.Json.JsonSerializer.Serialize(result);
        Assert.DoesNotContain("HSE400", text, StringComparison.Ordinal);
        Assert.DoesNotContain("FG_", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Лише_сховані_рядки_місяць_не_названо()
        => Assert.Null((await Arrange(sourceVisible: true, visibleRow: false).HandleAsync(Document, Period, null, CancellationToken.None)).SourceIssues);

    private static GetCalculationIssuesHandler Arrange(bool sourceVisible, bool visibleRow)
    {
        var template = new TemplateBuilder();
        var openSheet = template.Sheet("S1");
        var open = template.Table(openSheet, "T1");
        var hiddenSheet = template.Sheet("S2");
        var hidden = template.Table(hiddenSheet, "T2");
        var snapshot = template.Build();
        var profile = new AccessBuilder { UserId = 9 }
            .Permission(GetCalculationIssuesHandler.Permission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read)
            .Deny(ResourceKind.Sheet, hiddenSheet.Id)
            .Build();

        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(profile);
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.CanReadDocumentsAsync(Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
              .Returns(new Dictionary<long, EditDecision> { [Source] = sourceVisible ? EditDecision.Allow() : EditDecision.Deny(EditDenyReason.NoGrant) });
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
              .Returns(call => DocumentReadScope.For(call.Arg<AccessProfile>(), AccessBuilder.ProjectId, snapshot));

        var issues = Substitute.For<ICalculationIssueStore>();
        issues.ListAsync(Document, Period, null, Arg.Any<CancellationToken>()).Returns([]);

        SourceEmptyMonthConsumerRow[] rows =
        [
            .. visibleRow ? new[] { new SourceEmptyMonthConsumerRow(open.Id, "T1", null, "R-OPEN", ["FG_Internal"]) } : [],
            new SourceEmptyMonthConsumerRow(hidden.Id, "T2", null, "R-HIDDEN", ["FG_HMB"]),
        ];
        var reader = Substitute.For<ISourceIssueReader>();
        reader.ListSourceIssuesAsync(Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns([]);
        reader.ListEmptyMonthsAsync(Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
              .Returns([new SourceEmptyMonthRow(Period, 11, Period, Source, "HSE400_PRJ", "HSE400-2099", rows)]);

        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);

        return new GetCalculationIssuesHandler(issues, access, user, sourceIssues: reader);
    }
}
