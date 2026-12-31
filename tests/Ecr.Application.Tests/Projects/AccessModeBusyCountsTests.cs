// tests/Ecr.Application.Tests/Projects/AccessModeBusyCountsTests.cs
using Ecr.Application.Common;
using Ecr.Application.Documents.StandIns;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Projects;

/// <summary>
/// ✎ access-med AC-6 (L): відмова <c>accessModeBusy</c> називає ПОВНІ кількості причин, а не обрізані стелею переліку
/// (сховище віддає не більше 200 причин кожного виду). Чужа передача, видана адміністратором, рахується як будь-яка не власника
/// (fail-closed: перемикання не вмикається, доки вона діє) — навмисно не змінено.
/// </summary>
/// <remarks>Мутація (локально): у <c>BusyAsync</c> брати кількості з переліку, а не зі <c>store.CountBusyAsync</c> — червоніє.</remarks>
public sealed class AccessModeBusyCountsTests
{
    private const int ProjectId = 41;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "access-med")]
    public async Task Відмова_несе_повні_кількості_а_не_стелю_переліку()
    {
        var project = new Project(
            EcrCode.Create("BUSY_2026"), new LocalizedText(new Dictionary<string, string> { ["en"] = "B" }),
            new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), 1, PeriodKind.Monthly, 1, "Asia/Atyrau");
        var listed = Enumerable.Range(1, 200)
            .Select(i => new AccessModeBusyItem(AccessModeBusyItem.Submitted, i, "D" + i, "S1", null, 202601, null, null, 0))
            .ToList();

        var store = Substitute.For<IDocumentAccessModeStore>();
        store.FindForUpdateAsync(ProjectId, Arg.Any<CancellationToken>()).Returns(project);
        store.ListBusyAsync(ProjectId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(listed);
        store.CountBusyAsync(ProjectId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(
            new Dictionary<string, int>
            {
                [AccessModeBusyItem.Submitted] = 450, [AccessModeBusyItem.Filled] = 7, [AccessModeBusyItem.Foreign] = 3,
            });
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(new AccessBuilder { UserId = 9 }
            .Permission("Project.Manage").Permission("Security.ManageRoles").Permission("Document.View")
            .Grant(ResourceKind.Project, ProjectId, GrantLevel.Manage).Build());
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);
        var uow = Substitute.For<IUnitOfWork>();
        uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task>>()(CancellationToken.None));

        var standIns = Substitute.For<IOwnerStandInStore>();
        var handler = new ChangeDocumentAccessModeHandler(
            store, access, uow, Substitute.For<IAuditWriter>(), user, Substitute.For<IClock>(), standIns,
            new OwnerStandInEnding(standIns, Substitute.For<IAuditWriter>(), user, Substitute.For<IClock>()));

        var error = await Assert.ThrowsAsync<DomainException>(
            () => handler.HandleAsync(ProjectId, DocumentAccessMode.OwnerScoped, CancellationToken.None));

        Assert.Equal("450", error.Details!["submittedCount"]);
        Assert.Equal("7", error.Details["filledCount"]);
        Assert.Equal("3", error.Details["foreignCount"]);
    }
}