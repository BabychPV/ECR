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
