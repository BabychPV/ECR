// tests/Ecr.Application.Tests/Documents/MonthOwnerReadScopeTests.cs
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>Whose month a column belongs to is asked only for a reader whose limits differ between months.</summary>
public sealed class MonthOwnerReadScopeTests
{
    private const int Version = 7;
    private const long Document = 30;
    private static readonly PeriodKey September = new(202609);

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "Q-17")]
    [InlineData("limited to months", true, false)]
    [InlineData("whole project", false, true)]
    [InlineData("whole project, column denied", false, false)]
    [InlineData("owner decides", true, false)]
    public async Task Months_of_the_columns_are_asked_only_where_they_matter(string reader, bool asked, bool visible)
    {
        var template = new TemplateBuilder { TemplateVersionId = Version };
        var table = template.Table(template.Sheet("S03"), "T3_00");
        var january = template.Column(table, "M01", CellDataType.Decimal);
        var snapshot = template.Build();
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(Version, Arg.Any<CancellationToken>()).Returns(snapshot);
        var router = Substitute.For<IMonthColumnRouter>();
        router.Enabled.Returns(true);
        router.AppliesToTable(Arg.Any<TableDef>()).Returns(true);
        router.GetDocumentAsync(Document, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new MonthRoutingDocument(Document, AccessBuilder.ProjectId, Version));
        router.ForeignColumnsAsync(
                Arg.Any<MonthRoutingDocument>(), Arg.Any<TableDef>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns([new ForeignColumn(january, new PeriodKey(202601))]);
        var limits = DocumentReadScope.For(ProfileOf(reader, january.Id), AccessBuilder.ProjectId, snapshot);

        var scope = await MonthOwnerReadScope.InPeriodAsync(router, metadata, Document, September, limits, CancellationToken.None);

        Assert.Equal(visible, scope.CanReadColumn(january.Id));
        Assert.Equal(asked, router.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IMonthColumnRouter.GetDocumentAsync)));
    }

    /// <summary>A project on two versions: whose month a column is matters only in the year in which the version changes, and to who has something closed.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Decision", "Q-17")]
    [InlineData(202607, true, true)]
    [InlineData(202607, false, false)]
    [InlineData(202601, true, false)]
    [InlineData(202701, true, false)]
    public async Task Months_are_asked_in_the_year_in_which_the_version_changes(int from, bool closes, bool asked)
    {
        const int former = 6;
        var newer = new TemplateBuilder { TemplateVersionId = Version };
        newer.Column(newer.Table(newer.Sheet("S03"), "T3_00"), "M01", CellDataType.Decimal);
        var older = new TemplateBuilder { TemplateVersionId = former, NextId = 100 };
        var january = older.Column(older.Table(older.Sheet("S03"), "T3_00"), "M01", CellDataType.Decimal);
        var today = newer.Build();
        var all = today with
        {
            Sheets = [.. today.Sheets, .. older.Build().Sheets],
            VersionsByMonth = [new TimelineEntry(202501, former), new TimelineEntry(from, Version)],
        };
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(today);
        var router = Substitute.For<IMonthColumnRouter>();
        router.Enabled.Returns(true);
        router.GetDocumentAsync(Document, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new MonthRoutingDocument(Document, AccessBuilder.ProjectId, Version));
        var limits = DocumentReadScope.For(
            ProfileOf(closes ? "whole project, column denied" : "whole project", january.Id), AccessBuilder.ProjectId, all);

        await MonthOwnerReadScope.InPeriodAsync(router, metadata, Document, September, limits, CancellationToken.None);

        Assert.Equal(asked, router.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IMonthColumnRouter.GetDocumentAsync)));
    }

    private static AccessProfile ProfileOf(string reader, int columnDefId)
    {
        if (reader == "limited to months")
        {
            return NarrowedReader.Of(September.Value, September.Value);
        }

        IReadOnlySet<int> ownerScoped = reader == "owner decides" ? new HashSet<int> { AccessBuilder.ProjectId } : new HashSet<int>();
        var whole = new AccessBuilder { UserId = 9, OwnerScopedProjects = ownerScoped }.Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);
        return reader == "whole project, column denied" ? whole.Deny(ResourceKind.Column, columnDefId).Build() : whole.Build();
    }
}
