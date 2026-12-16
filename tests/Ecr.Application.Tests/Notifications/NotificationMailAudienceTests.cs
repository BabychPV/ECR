// tests/Ecr.Application.Tests/Notifications/NotificationMailAudienceTests.cs
using Ecr.Application.Common;
using Ecr.Application.Notifications;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Notifications;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Notifications;

/// <summary>
/// ✎ fx-workflow-mail-silent (16.12): екран правил несе «скільки активних користувачів без пошти» — і після читання,
/// і після збереження матриці (відповідь PUT замінює кеш екрана; без числа попередження зникало б після «Зберегти»).
/// </summary>
/// <remarks>⛔ ДОКАЗ (мутація): у будь-якому з двох обробників не заповнити <c>MailAudience</c> — червоніє відповідний Assert.</remarks>
public sealed class NotificationMailAudienceTests
{
    private const int Actor = 7;

    private readonly FakeNotificationStore _store = new() { Audience = new NotificationMailAudience(12, 9) };
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();

    public NotificationMailAudienceTests()
    {
        _user.UserId.Returns(Actor);
        _access.BuildProfileAsync(Actor, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = Actor }.Permission(ListNotificationChannelsHandler.Permission).Build());
        TransactionProbe.Attach(_uow, _audit);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "D-451")]
    public async Task Матриця_несе_число_користувачів_без_пошти_і_після_читання_і_після_збереження()
    {
        var read = await new GetNotificationRulesHandler(_store, _access, _user).HandleAsync(CancellationToken.None);
        Assert.Equal(new NotificationMailAudience(12, 9), read.MailAudience);

        var saved = await new ReplaceNotificationRulesHandler(
                _store, _access, _uow, _audit, _user, Substitute.For<IClock>())
            .HandleAsync([], CancellationToken.None);
        Assert.Equal(new NotificationMailAudience(12, 9), saved.MailAudience);
    }
}
