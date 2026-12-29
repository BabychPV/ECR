using Ecr.Application.Common;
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

/// <summary>
/// F337: a year document asked for its tables of January only, and the events of the other months were nowhere to be seen. The answer names the
/// months of a table of source events; a table filled in by hand stays one for the whole year.
/// </summary>
public sealed class GetDocumentTablesEventMonthsTests
{
    private const long Document = 810;
    private const int Version = 12;
    private const int January = 209901;

    [Fact]
    [Trait("Requirement", "F337")]
    public async Task Only_a_table_of_source_events_names_its_months()
    {
        var (template, events, manual) = Template();

        var tables = await AskAsync(template, new MonthlyEventTables(
            new HashSet<int> { events.Id },
            [new(events.Id, January, 1, events.Id, Version), new(events.Id, 209903, 33, events.Id, Version)]));

        Assert.Equal(
            [new TableMonthInstanceDto(January, 1), new TableMonthInstanceDto(209903, 33)],
            tables.Single(t => t.TableDefId == events.Id).MonthInstances);
        Assert.Null(tables.Single(t => t.TableDefId == manual.Id).MonthInstances);
    }

    /// <summary>The mark is there before the first event: the page has to say which month the table shows.</summary>
    [Fact]
    [Trait("Requirement", "F337")]
    public async Task A_table_without_events_yet_is_marked_too()
    {
        var (template, events, _) = Template();

        var tables = await AskAsync(template, new MonthlyEventTables(new HashSet<int> { events.Id }, []));

        Assert.Empty(tables.Single(t => t.TableDefId == events.Id).MonthInstances!);
    }

    private static (TemplateBuilder Template, TableDef Events, TableDef Manual) Template()
    {
        var template = new TemplateBuilder { TemplateVersionId = Version };
        var sheet = template.Sheet("PLANT");
        var events = template.Table(sheet, "EVENTS", TableRowMode.Dynamic, TableLayoutKind.Static);
        template.Column(events, "C1");
        var manual = template.Table(sheet, "MANUAL", TableRowMode.Dynamic, TableLayoutKind.Static);
        template.Column(manual, "C1");
        return (template, events, manual);
    }

    private static async Task<IReadOnlyList<DocumentTableDto>> AskAsync(TemplateBuilder template, MonthlyEventTables months)
    {
        var snapshot = template.Build() with { YearLayout = true };
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(
            new AccessBuilder { UserId = 9 }.Permission(GetDocumentTablesHandler.Permission)
                .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Build());
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
            .Returns(call => DocumentReadScope.For(call.Arg<AccessProfile>(), AccessBuilder.ProjectId, snapshot));
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(Version, Arg.Any<CancellationToken>()).Returns(snapshot);
        var rows = Substitute.For<IRowStore>();
        rows.GetTableInstancesAsync(Document, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns([.. snapshot.Sheets.SelectMany(s => s.Tables).Select((t, i) => new TableInstanceRef(i + 1, Document, t.Id, Version, January))]);
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);
        var eventTables = Substitute.For<IMonthlyEventTables>();
        eventTables.ReadAsync(Document, snapshot, 2099, Arg.Any<CancellationToken>()).Returns(months);
        var copies = Substitute.For<IDocumentSheetCopyStore>();
        copies.ListGroupsAsync(Document, Arg.Any<CancellationToken>()).Returns([]);
        copies.ChatMessageCountsAsync(Document, Arg.Any<CancellationToken>()).Returns(new Dictionary<long, int>());

        return await new GetDocumentTablesHandler(rows, Substitute.For<IPermitBindingStore>(), metadata, access, user, copies, eventTables: eventTables)
            .HandleAsync(Document, January, CancellationToken.None);
    }
}
