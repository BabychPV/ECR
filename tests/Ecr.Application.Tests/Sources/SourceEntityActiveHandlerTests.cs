using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Sources;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Sources;

/// <summary>
/// fx-source-entity-active-toggle: окрему сутність збору адміністратор вимикає і вмикає з інтерфейсу —
/// <c>PUT /api/v1/sources/{id}/active</c> — замість правки бази.
/// </summary>
/// <remarks>
/// Правило загальне: будь-яка сутність будь-якого з'єднання (тут — дві різні, створені в тесті), без кодів і id живих даних.
/// </remarks>
public sealed class SourceEntityActiveHandlerTests
{
    private const int EntityId = 21;
    private const int ScheduleId = 7;
    private const int StreamId = 61;

    private readonly ICollectionStore _sources = Substitute.For<ICollectionStore>();
    private readonly ICollectionScheduleStore _schedules = Substitute.For<ICollectionScheduleStore>();
    private readonly IBackgroundJobScheduler _scheduler = Substitute.For<IBackgroundJobScheduler>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly ICalcSubjectSyncStore _streams = Substitute.For<ICalcSubjectSyncStore>();
    private readonly SourceEntity _entity = new(3, "Flare_A_Element", RegistrySourceKind.External);
    private readonly CollectionSchedule _schedule = new(EntityId, "0 */15 * * * ?");

    public SourceEntityActiveHandlerTests()
    {
        _user.UserId.Returns(9);
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task>>()(call.Arg<CancellationToken>()));
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission("Integration.Manage").Build());
        _sources.FindSourceEntityAnyStateAsync(EntityId, Arg.Any<CancellationToken>()).Returns(_entity);
        _schedules.FindSourceEntityAsync(EntityId, Arg.Any<CancellationToken>())
            .Returns(new SourceEntityScheduling("Flare_A_Element", null, ScheduleId, 3, "SRC", RegistrySourceKind.External));
        _schedules.FindAsync(ScheduleId, Arg.Any<CancellationToken>())
            .Returns(new ScheduledSourceEntity(_schedule, "Flare_A_Element", null, 3, "SRC", RegistrySourceKind.External));
        _scheduler.IsValidCron(Arg.Any<string>(), out Arg.Any<string?>()).Returns(true);
        _streams.ListScheduledBySourceEntityAsync(EntityId, Arg.Any<CancellationToken>())
            .Returns([(StreamId, "0 0 * * * ?")]);
    }

    private SetSourceEntityActiveHandler Handler()
        => new(_sources, _schedules, new CollectionScheduleApplier(_scheduler), _scheduler, _access, _user, _uow, _audit, Substitute.For<IClock>(), _streams);

    [Fact]
    [Trait("Requirement", "ФВ-13.13")]
    public async Task Вимкнення_зберігається_пишеться_в_журнал_і_знімає_розклад_з_планувальника()
    {
        var dto = await Handler().HandleAsync(EntityId, isActive: false, CancellationToken.None);

        Assert.False(dto.IsActive);
        await _sources.Received(1).SaveSourceEntityAsync(Arg.Is<SourceEntity>(e => !e.IsActive), Arg.Any<CancellationToken>());
        await _audit.Received(1).WriteStructureChangeAsync(
            Arg.Is<StructureChangeRecord>(r =>
                r.Operation == SetSourceEntityActiveHandler.AuditOperation
                && r.EntityType == "ext.SourceEntity"
                && r.OldJson!.Contains("\"isActive\":true", StringComparison.Ordinal)
                && r.NewJson!.Contains("\"isActive\":false", StringComparison.Ordinal)
                && r.ChangeReason!.Contains(SetSourceEntityActiveHandler.DeactivatedReasonKey, StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
        await _scheduler.Received(1).UnscheduleAsync<ICollectionJob>(
            CollectionScheduleApplier.PayloadOf(EntityId), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Огляд #1280 (LOW): потоки зовнішніх розрахунків, що читають вимкнену сутність, знімаються з планувальника (інакше кожен
    /// тик — ECR-CALC-0409); увімкнення повертає їх за власним cron.
    /// </summary>
    /// <remarks>Мутація: прибрати зняття потоків — червоне перше твердження; прибрати повернення — друге.</remarks>
    [Fact]
    [Trait("Requirement", "ФВ-13.13")]
    public async Task Потоки_розрахунків_вимкненої_сутності_знімаються_і_повертаються()
    {
        await Handler().HandleAsync(EntityId, isActive: false, CancellationToken.None);
        await _scheduler.Received(1).UnscheduleAsync<ICalcSubjectSyncJob>(new CalcSubjectSyncRequest(StreamId), Arg.Any<CancellationToken>());

        await Handler().HandleAsync(EntityId, isActive: true, CancellationToken.None);
        await _scheduler.Received(1).ScheduleAsync<ICalcSubjectSyncJob>("0 0 * * * ?", new CalcSubjectSyncRequest(StreamId), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Requirement", "ФВ-13.13")]
    public async Task Увімкнення_повертає_збір_і_розклад_у_планувальник()
    {
        _entity.Deactivate();

        var dto = await Handler().HandleAsync(EntityId, isActive: true, CancellationToken.None);

        Assert.True(dto.IsActive);
        await _audit.Received(1).WriteStructureChangeAsync(
            Arg.Is<StructureChangeRecord>(r => r.ChangeReason!.Contains(SetSourceEntityActiveHandler.ActivatedReasonKey, StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
        await _scheduler.Received(1).ScheduleAsync<ICollectionJob>(
            _schedule.CronExpression, CollectionScheduleApplier.PayloadOf(EntityId), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Requirement", "ФВ-13.13")]
    public async Task Увімкнення_без_розкладу_нічого_не_ставить()
    {
        _entity.Deactivate();
        _schedules.FindSourceEntityAsync(EntityId, Arg.Any<CancellationToken>())
            .Returns(new SourceEntityScheduling("Flare_A_Element", null, null, 3, "SRC", RegistrySourceKind.External));

        await Handler().HandleAsync(EntityId, isActive: true, CancellationToken.None);

        await _scheduler.DidNotReceiveWithAnyArgs().ScheduleAsync<ICollectionJob>(default!, default!, default);
    }

    [Theory]
    [Trait("Requirement", "ФВ-13.13")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Повтор_того_самого_стану_ідемпотентний_без_запису_й_журналу(bool state)
    {
        if (!state)
        {
            _entity.Deactivate();
        }

        var dto = await Handler().HandleAsync(EntityId, state, CancellationToken.None);

        Assert.Equal(state, dto.IsActive);
        await _sources.DidNotReceiveWithAnyArgs().SaveSourceEntityAsync(default!, default);
        await _audit.DidNotReceiveWithAnyArgs().WriteStructureChangeAsync(default!, default);
        await _scheduler.DidNotReceiveWithAnyArgs().UnscheduleAsync<ICollectionJob>(default!, default);
        await _scheduler.DidNotReceiveWithAnyArgs().ScheduleAsync<ICollectionJob>(default!, default!, default);
    }

    /// <summary>AC-U: інша сутність іншого з'єднання — те саме правило, без особливих кодів.</summary>
    [Fact]
    [Trait("Requirement", "ФВ-13.13")]
    public async Task Інша_сутність_іншого_зʼєднання_вимикається_так_само()
    {
        var other = new SourceEntity(44, "Any_View_V", RegistrySourceKind.External, SourceEntityKind.TemplateView);
        _sources.FindSourceEntityAnyStateAsync(55, Arg.Any<CancellationToken>()).Returns(other);
        _schedules.FindSourceEntityAsync(55, Arg.Any<CancellationToken>()).Returns((SourceEntityScheduling?)null);

        var dto = await Handler().HandleAsync(55, isActive: false, CancellationToken.None);

        Assert.False(dto.IsActive);
        Assert.False(other.IsActive);
        await _audit.ReceivedWithAnyArgs(1).WriteStructureChangeAsync(default!, default);
    }

    [Fact]
    [Trait("Requirement", "ФВ-13.13")]
    public async Task Без_права_403_і_неіснуюча_сутність_404()
    {
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(new AccessBuilder { UserId = 9 }.Build());
        await Assert.ThrowsAsync<AccessDeniedException>(() => Handler().HandleAsync(EntityId, false, CancellationToken.None));
        await _sources.DidNotReceiveWithAnyArgs().FindSourceEntityAnyStateAsync(default, default);

        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission("Integration.Manage").Build());
        await Assert.ThrowsAsync<NotFoundException>(() => Handler().HandleAsync(404, false, CancellationToken.None));
    }
}
