using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Sources.Deletion;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Sources;

/// <summary>
/// integ-source-delete-cascade (рішення людини 17.12 «Кошик 30 днів + блок»): видалення з'єднання, сутності збору й потоку —
/// перегляд наслідків, підтвердження назвою, причина, <c>If-Match</c> + хеш наслідків, права, блок 409, «зайнято» 409, м'яке
/// видалення з журналом і задачею стирання, відновлення в межах утримання.
/// </summary>
/// <remarks>
/// ⚠ Правило загальне: об'єкти з довільними кодами, збирачі — підставні (жодних кодів PI чи живих id).
/// Мутації (AC-R): прибрати блок — червоніє <c>Блок_409_*</c>; прибрати перевірку назви — <c>Назва_не_збіглась_*</c>;
/// прибрати друге право потоку — <c>Потік_без_права_розрахунку_*</c>.
/// </remarks>
public sealed class SourceDeleteHandlerTests
{
    private const int UserId = 9;
    private const int EntityId = 41;
    private const int StreamId = 77;
    private const int SourceId = 5;
    private static readonly DateTime Now = new(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);

    private readonly ISourceDeletionStore _store = Substitute.For<ISourceDeletionStore>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly IBackgroundJobScheduler _jobs = Substitute.For<IBackgroundJobScheduler>();
    private readonly ICalcSubjectSourceLock _lock = Substitute.For<ICalcSubjectSourceLock>();
    private readonly ISourceDeletionScheduling _scheduling = Substitute.For<ISourceDeletionScheduling>();
    private readonly FakeProvider _provider = new();

    private readonly SourceDeletionScope _entityScope = new(
        SourceDeletionKind.SourceEntity, EntityId, "ANY_VIEW", "Any view", "v1", SourceId, [EntityId, 42], [StreamId], null);

    private readonly SourceDeletionScope _streamScope = new(
        SourceDeletionKind.CalcSubject, StreamId, "ANY_STREAM", "Any stream", "v7", SourceId, [], [StreamId], null);

    public SourceDeleteHandlerTests()
    {
        _user.UserId.Returns(UserId);
        _clock.UtcNow.Returns(Now);
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task>>()(call.Arg<CancellationToken>()));
        Grant("Integration.Manage", "Calculation.ManageSourceBinding");
        _store.ResolveScopeAsync(SourceDeletionKind.SourceEntity, EntityId, Arg.Any<CancellationToken>()).Returns(_entityScope);
        _store.ResolveScopeAsync(SourceDeletionKind.CalcSubject, StreamId, Arg.Any<CancellationToken>()).Returns(_streamScope);
        _store.SoftDeleteAsync(Arg.Any<SourceDeletionScope>(), Arg.Any<SourceSoftDelete>(), Arg.Any<CancellationToken>()).Returns(301);
        _jobs.EnqueueCoalescedDelayedAsync<ISourceDeletionPurgeJob>(
                Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns("ISourceDeletionPurgeJob-1");
        _lock.TryEnterAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Substitute.For<IAsyncDisposable>());
        _provider.Groups.Add(new SourceDeleteImpactGroup(SourceDeleteImpactKinds.Streams, 1, [new("ANY_STREAM", null, "notApproved", "2 months")]));
        _provider.Counts["calc.CalculationResult"] = 613;
    }

    private void Grant(params string[] permissions)
    {
        var builder = new AccessBuilder { UserId = UserId };
        foreach (var permission in permissions)
        {
            builder.Permission(permission);
        }

        _access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(builder.Build());
    }

    private SourceDeleteHandler Handler(int retentionDays = 30)
        => new(_store, [_provider], _access, _user, _uow, _audit, _clock, _jobs, new SourceDeletionPolicy(retentionDays, 100), _lock, _scheduling);

    private async Task<SourceDeleteRequest> ValidRequestAsync(SourceDeletionKind kind, int id)
    {
        var preview = await Handler().PreviewAsync(kind, id, CancellationToken.None);
        return new SourceDeleteRequest(preview.Name, "duplicate connection", preview.ImpactHash);
    }

    [Fact]
    [Trait("Requirement", "SRC-DEL-AC-U")]
    public async Task Перегляд_зводить_групи_й_лічильники_всіх_збирачів_і_дає_стабільний_хеш()
    {
        var first = await Handler().PreviewAsync(SourceDeletionKind.SourceEntity, EntityId, CancellationToken.None);
        var second = await Handler().PreviewAsync(SourceDeletionKind.SourceEntity, EntityId, CancellationToken.None);

        Assert.Equal("Any view", first.Name);
        Assert.Equal("v1", first.Version);
        Assert.Null(first.Blocker);
        Assert.Equal(613, first.Counts["calc.CalculationResult"]);
        Assert.Contains(first.Groups, g => g.Kind == SourceDeleteImpactKinds.Streams && g.Items[0].Code == "ANY_STREAM");
        Assert.Equal(30, first.RetentionDays);
        Assert.Equal(first.ImpactHash, second.ImpactHash);

        _provider.Counts["calc.CalculationResult"] = 614;
        var changed = await Handler().PreviewAsync(SourceDeletionKind.SourceEntity, EntityId, CancellationToken.None);
        Assert.NotEqual(first.ImpactHash, changed.ImpactHash);
    }

    [Fact]
    [Trait("Requirement", "SRC-DEL-AC-0")]
    public async Task Видалення_мяке_з_журналом_задачею_стирання_і_зняттям_розкладів()
    {
        var request = await ValidRequestAsync(SourceDeletionKind.SourceEntity, EntityId);

        var accepted = await Handler().DeleteAsync(SourceDeletionKind.SourceEntity, EntityId, "\"v1\"", request, CancellationToken.None);

        Assert.Equal(301, accepted.DeletionId);
        Assert.Equal("ISourceDeletionPurgeJob-1", accepted.JobId);
        Assert.Equal(Now.AddDays(30), accepted.PurgeAfter);
        await _store.Received(1).SoftDeleteAsync(
            _entityScope,
            Arg.Is<SourceSoftDelete>(d => d.UserId == UserId && d.Reason == "duplicate connection" && d.ImpactHash == request.ImpactHash
                                          && d.PurgeAfter == Now.AddDays(30) && d.ImpactJson.Contains("calc.CalculationResult", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
        await _audit.Received(1).WriteSecurityEventAsync(
            Arg.Is<SecurityEventRecord>(e => e.EventType == SourceDeleteKeys.DeletedEvent
                                             && e.DetailsJson!.Contains("duplicate connection", StringComparison.Ordinal)
                                             && e.DetailsJson.Contains(request.ImpactHash!, StringComparison.Ordinal)
                                             && e.DetailsJson.Contains("ANY_VIEW", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
        await _jobs.Received(1).EnqueueCoalescedDelayedAsync<ISourceDeletionPurgeJob>(
            Arg.Any<string>(), Arg.Is<object?>(p => Equals(p, new SourceDeletionPurgeRequest(301))),
            TimeSpan.FromDays(30), Arg.Any<CancellationToken>(), UserId);
        await _store.Received(1).SetJobAsync(301, "ISourceDeletionPurgeJob-1", Arg.Any<CancellationToken>());
        await _scheduling.Received(1).UnscheduleAsync(
            Arg.Is<IReadOnlyList<int>>(e => e.SequenceEqual(new[] { EntityId, 42 })),
            Arg.Is<IReadOnlyList<int>>(s => s.SequenceEqual(new[] { StreamId })),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Requirement", "SRC-DEL-AC-0")]
    public async Task Утримання_0_днів_задача_стирання_не_стартує_раніше_за_фіксацію_транзакції()
    {
        // AC-0 на копії live (retention 0): задача з нульовою затримкою стартувала ДО коміту транзакції видалення і падала
        // на PK_JobProgress (рядок Queued ще не зафіксований). Стерти «одразу» = щонайменше хвилина після коміту.
        var request = await ValidRequestAsync(SourceDeletionKind.SourceEntity, EntityId);

        var accepted = await Handler(retentionDays: 0).DeleteAsync(SourceDeletionKind.SourceEntity, EntityId, "\"v1\"", request, CancellationToken.None);

        Assert.Equal(Now, accepted.PurgeAfter);
        await _jobs.Received(1).EnqueueCoalescedDelayedAsync<ISourceDeletionPurgeJob>(
            Arg.Any<string>(), Arg.Any<object?>(), Arg.Is<TimeSpan>(d => d >= TimeSpan.FromMinutes(1)), Arg.Any<CancellationToken>(), UserId);
    }

    [Theory]
    [InlineData("any view")]
    [InlineData("Any view ")]
    [InlineData("")]
    [Trait("Requirement", "SRC-DEL-AC-R")]
    public async Task Назва_не_збіглась_точно_422_і_нічого_не_видалено(string typed)
    {
        var valid = await ValidRequestAsync(SourceDeletionKind.SourceEntity, EntityId);

        var ex = await Assert.ThrowsAnyAsync<EcrException>(() => Handler().DeleteAsync(
            SourceDeletionKind.SourceEntity, EntityId, "\"v1\"", valid with { ConfirmName = typed }, CancellationToken.None));

        Assert.Equal("ECR-REQ-0422", ex.ErrorCode);
        Assert.Equal(SourceDeleteKeys.NameMismatch, ex.Details!["messageKey"]);
        await NothingDeletedAsync();
    }

    [Fact]
    [Trait("Requirement", "SRC-DEL-AC-3")]
    public async Task Без_причини_422()
    {
        var valid = await ValidRequestAsync(SourceDeletionKind.SourceEntity, EntityId);

        var ex = await Assert.ThrowsAnyAsync<EcrException>(() => Handler().DeleteAsync(
            SourceDeletionKind.SourceEntity, EntityId, "\"v1\"", valid with { Reason = "  " }, CancellationToken.None));

        Assert.Equal(SourceDeleteKeys.ReasonRequired, ex.Details!["messageKey"]);
        await NothingDeletedAsync();
    }

    [Fact]
    [Trait("Requirement", "SRC-DEL-AC-3")]
    public async Task Без_IfMatch_422_а_чужа_версія_409()
    {
        var valid = await ValidRequestAsync(SourceDeletionKind.SourceEntity, EntityId);

        var missing = await Assert.ThrowsAnyAsync<EcrException>(() => Handler().DeleteAsync(
            SourceDeletionKind.SourceEntity, EntityId, null, valid, CancellationToken.None));
        Assert.Equal(SourceDeleteKeys.IfMatchRequired, missing.Details!["messageKey"]);

        var stale = await Assert.ThrowsAnyAsync<EcrException>(() => Handler().DeleteAsync(
            SourceDeletionKind.SourceEntity, EntityId, "\"v0\"", valid, CancellationToken.None));
        Assert.Equal("ECR-JOB-0409", stale.ErrorCode);
        Assert.Equal(SourceDeleteKeys.Changed, stale.Details!["messageKey"]);
        await NothingDeletedAsync();
    }

    [Fact]
    [Trait("Requirement", "SRC-DEL-AC-3")]
    public async Task Перелік_наслідків_змінився_після_перегляду_409_deleteImpactChanged()
    {
        var valid = await ValidRequestAsync(SourceDeletionKind.SourceEntity, EntityId);
        _provider.Counts["calc.CalculationResult"] = 700;

        var ex = await Assert.ThrowsAnyAsync<EcrException>(() => Handler().DeleteAsync(
            SourceDeletionKind.SourceEntity, EntityId, "\"v1\"", valid, CancellationToken.None));

        Assert.Equal("ECR-JOB-0409", ex.ErrorCode);
        Assert.Equal(SourceDeleteKeys.ImpactChanged, ex.Details!["messageKey"]);
        await NothingDeletedAsync();
    }

    [Theory]
    [InlineData(SourceDeleteKeys.Approved)]
    [InlineData(SourceDeleteKeys.Archived)]
    [InlineData(SourceDeleteKeys.StreamValue)]
    [InlineData(SourceDeleteKeys.ShadowExists)]
    [Trait("Requirement", "SRC-DEL-AC-1")]
    public async Task Блок_409_з_переліком_і_без_видалення(string key)
    {
        _provider.Blocks.Add(new SourceDeleteBlocker(key, [new("ANY_STREAM", null, "Approved", "2026-03")]));
        var preview = await Handler().PreviewAsync(SourceDeletionKind.SourceEntity, EntityId, CancellationToken.None);
        Assert.Equal(key, preview.Blocker);

        var ex = await Assert.ThrowsAnyAsync<EcrException>(() => Handler().DeleteAsync(
            SourceDeletionKind.SourceEntity, EntityId, "\"v1\"",
            new SourceDeleteRequest(preview.Name, "why", preview.ImpactHash), CancellationToken.None));

        Assert.Equal("ECR-JOB-0409", ex.ErrorCode);
        Assert.Equal(key, ex.Details!["messageKey"]);
        var items = Assert.IsAssignableFrom<IEnumerable<SourceDeleteImpactItem>>(ex.Details["items"]);
        Assert.Contains(items, i => i.Code == "ANY_STREAM" && i.Detail == "2026-03");
        await NothingDeletedAsync();
    }

    [Fact]
    [Trait("Requirement", "SRC-DEL-AC-2")]
    public async Task Іде_синк_чи_розрахунок_409_deleteBusy()
    {
        var valid = await ValidRequestAsync(SourceDeletionKind.SourceEntity, EntityId);
        _provider.Running.Add(new SourceDeleteImpactItem("ANY_STREAM", null, "Running", "sync"));

        var ex = await Assert.ThrowsAnyAsync<EcrException>(() => Handler().DeleteAsync(
            SourceDeletionKind.SourceEntity, EntityId, "\"v1\"", valid, CancellationToken.None));

        Assert.Equal(SourceDeleteKeys.Busy, ex.Details!["messageKey"]);
        await NothingDeletedAsync();
    }

    [Fact]
    [Trait("Requirement", "SRC-DEL-AC-2")]
    public async Task Замок_синку_зайнятий_іншим_інстансом_409_deleteBusy()
    {
        var valid = await ValidRequestAsync(SourceDeletionKind.SourceEntity, EntityId);
        _lock.TryEnterAsync(SourceId, Arg.Any<CancellationToken>()).Returns((IAsyncDisposable?)null);

        var ex = await Assert.ThrowsAnyAsync<EcrException>(() => Handler().DeleteAsync(
            SourceDeletionKind.SourceEntity, EntityId, "\"v1\"", valid, CancellationToken.None));

        Assert.Equal(SourceDeleteKeys.Busy, ex.Details!["messageKey"]);
        await NothingDeletedAsync();
    }

    [Fact]
    [Trait("Requirement", "SRC-DEL-AC-R")]
    public async Task Без_Integration_Manage_403()
    {
        Grant("Calculation.ManageSourceBinding", "Integration.View");

        await Assert.ThrowsAsync<AccessDeniedException>(
            () => Handler().PreviewAsync(SourceDeletionKind.SourceEntity, EntityId, CancellationToken.None));
        await Assert.ThrowsAsync<AccessDeniedException>(() => Handler().DeleteAsync(
            SourceDeletionKind.SourceEntity, EntityId, "\"v1\"", new SourceDeleteRequest("Any view", "x", "h"), CancellationToken.None));
        await NothingDeletedAsync();
    }

    [Fact]
    [Trait("Requirement", "SRC-DEL-AC-R")]
    public async Task Потік_без_права_розрахунку_403_а_з_ним_видаляється()
    {
        var valid = await ValidRequestAsync(SourceDeletionKind.CalcSubject, StreamId);
        Grant("Integration.Manage");

        await Assert.ThrowsAsync<AccessDeniedException>(() => Handler().DeleteAsync(
            SourceDeletionKind.CalcSubject, StreamId, "\"v7\"", valid, CancellationToken.None));
        await NothingDeletedAsync();

        Grant("Integration.Manage", "Calculation.ManageSourceBinding");
        var accepted = await Handler().DeleteAsync(SourceDeletionKind.CalcSubject, StreamId, "\"v7\"", valid, CancellationToken.None);
        Assert.Equal(301, accepted.DeletionId);
    }

    [Fact]
    [Trait("Requirement", "SRC-DEL-AC-2")]
    public async Task Повторне_видалення_того_самого_202_з_тим_самим_jobId()
    {
        _store.ResolveScopeAsync(SourceDeletionKind.SourceEntity, EntityId, Arg.Any<CancellationToken>())
            .Returns(_entityScope with { DeletedAt = Now.AddMinutes(-5) });
        _store.FindLiveAsync(SourceDeletionKind.SourceEntity, EntityId, Arg.Any<CancellationToken>())
            .Returns(View(SourceDeletionState.Deleted, jobId: "job-old"));

        var accepted = await Handler().DeleteAsync(
            SourceDeletionKind.SourceEntity, EntityId, "\"v1\"", new SourceDeleteRequest("Any view", "again", "h"), CancellationToken.None);

        Assert.Equal("job-old", accepted.JobId);
        Assert.Equal(301, accepted.DeletionId);
        await NothingDeletedAsync();
    }

    [Fact]
    [Trait("Requirement", "SRC-DEL-AC-2")]
    public async Task Відновлення_в_межах_утримання_повертає_розклади_знімає_задачу_і_пише_журнал()
    {
        _store.FindLiveAsync(SourceDeletionKind.SourceEntity, EntityId, Arg.Any<CancellationToken>())
            .Returns(View(SourceDeletionState.Deleted, jobId: "job-old"));
        _store.RestoreAsync(301, UserId, Now, Arg.Any<CancellationToken>()).Returns(new SourceRestored([EntityId], [StreamId]));

        var restored = await Handler().RestoreAsync(SourceDeletionKind.SourceEntity, EntityId, CancellationToken.None);

        Assert.Equal(SourceDeletionState.Restored, restored.State);
        await _scheduling.Received(1).RescheduleAsync(
            Arg.Is<IReadOnlyList<int>>(e => e.SequenceEqual(new[] { EntityId })),
            Arg.Is<IReadOnlyList<int>>(s => s.SequenceEqual(new[] { StreamId })), Arg.Any<CancellationToken>());
        await _jobs.Received(1).CancelQueuedAsync<ISourceDeletionPurgeJob>(SourceDeleteHandler.TargetKey(301), Arg.Is<string?>(x => x == null), Arg.Any<CancellationToken>());
        await _audit.Received(1).WriteSecurityEventAsync(
            Arg.Is<SecurityEventRecord>(e => e.EventType == SourceDeleteKeys.RestoredEvent), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Requirement", "SRC-DEL-AC-2")]
    public async Task Відновлення_після_початку_стирання_409()
    {
        _store.FindLiveAsync(SourceDeletionKind.SourceEntity, EntityId, Arg.Any<CancellationToken>())
            .Returns(View(SourceDeletionState.Purging, jobId: "job-old"));

        var ex = await Assert.ThrowsAnyAsync<EcrException>(
            () => Handler().RestoreAsync(SourceDeletionKind.SourceEntity, EntityId, CancellationToken.None));

        Assert.Equal(SourceDeleteKeys.RestoreExpired, ex.Details!["messageKey"]);
        await _store.DidNotReceiveWithAnyArgs().RestoreAsync(default, default, default, default);
    }

    [Fact]
    [Trait("Requirement", "SRC-DEL-AC-1")]
    public async Task Наслідки_й_блоки_рахуються_в_транзакції_видалення_після_замків_блоків()
    {
        // L-рев'ю #1300 HIGH-2: погодження між переглядом і записом не має проскочити — перелік і блоки рахуються ВСЕРЕДИНІ
        // транзакції видалення, після UPDLOCK/HOLDLOCK на стани аркушів (LockBlockersAsync).
        var request = await ValidRequestAsync(SourceDeletionKind.SourceEntity, EntityId);
        var inTx = false;
        var order = new List<string>();
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                inTx = true;
                try
                {
                    await call.Arg<Func<CancellationToken, Task>>()(call.Arg<CancellationToken>());
                }
                finally
                {
                    inTx = false;
                }
            });
        _store.LockBlockersAsync(Arg.Any<SourceDeletionScope>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                order.Add(inTx ? "lock:tx" : "lock:out");
                return Task.CompletedTask;
            });
        _provider.OnContribute = () => order.Add(inTx ? "impact:tx" : "impact:out");

        await Handler().DeleteAsync(SourceDeletionKind.SourceEntity, EntityId, "\"v1\"", request, CancellationToken.None);

        Assert.Equal(["lock:tx", "impact:tx"], order);
    }

    [Fact]
    [Trait("Requirement", "SRC-DEL-AC-1")]
    public async Task Погодження_що_зявилось_під_замком_після_перегляду_409_і_нічого_не_видалено()
    {
        var request = await ValidRequestAsync(SourceDeletionKind.SourceEntity, EntityId);

        // Погодження «прийшло» між переглядом і транзакцією: під замком збирач уже бачить блок.
        _store.LockBlockersAsync(Arg.Any<SourceDeletionScope>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _provider.Blocks.Add(new SourceDeleteBlocker(SourceDeleteKeys.Approved, [new("DOC-1", null, "Approved", "202602")]));
                return Task.CompletedTask;
            });

        var ex = await Assert.ThrowsAnyAsync<EcrException>(
            () => Handler().DeleteAsync(SourceDeletionKind.SourceEntity, EntityId, "\"v1\"", request, CancellationToken.None));

        Assert.Equal(SourceDeleteKeys.ImpactChanged, ex.Details!["messageKey"]);
        await NothingDeletedAsync();
    }

    [Fact]
    [Trait("Requirement", "SRC-DEL-AC-3")]
    public async Task Відновлення_сутності_з_потоками_без_права_розрахунку_403()
    {
        // L-рев'ю #1300 MED-5: відновлення повертає й потоки — те саме друге право, що й видалення.
        Grant("Integration.Manage");
        _store.FindLiveAsync(SourceDeletionKind.SourceEntity, EntityId, Arg.Any<CancellationToken>())
            .Returns(View(SourceDeletionState.Deleted, jobId: "job-old"));

        await Assert.ThrowsAsync<AccessDeniedException>(
            () => Handler().RestoreAsync(SourceDeletionKind.SourceEntity, EntityId, CancellationToken.None));

        await _store.DidNotReceiveWithAnyArgs().RestoreAsync(default, default, default, default);
    }

    [Fact]
    [Trait("Requirement", "SRC-DEL-AC-2")]
    public async Task Відновлення_зупиненого_блоком_до_першої_порції_дозволене()
    {
        _store.FindLiveAsync(SourceDeletionKind.SourceEntity, EntityId, Arg.Any<CancellationToken>())
            .Returns(View(SourceDeletionState.PurgeBlocked, jobId: "job-old") with { CanRestore = true, PurgeAfter = Now.AddDays(-1) });
        _store.RestoreAsync(301, UserId, Now, Arg.Any<CancellationToken>()).Returns(new SourceRestored([EntityId], [StreamId]));

        var restored = await Handler().RestoreAsync(SourceDeletionKind.SourceEntity, EntityId, CancellationToken.None);

        Assert.Equal(SourceDeletionState.Restored, restored.State);
    }

    private static SourceDeletionView View(SourceDeletionState state, string? jobId)
        => new(301, SourceDeletionKind.SourceEntity, EntityId, "ANY_VIEW", "Any view", Now.AddMinutes(-5), UserId, "why",
            Now.AddDays(29), state, 0, 0, jobId, SourceId, state == SourceDeletionState.Deleted);

    private async Task NothingDeletedAsync()
    {
        await _store.DidNotReceiveWithAnyArgs().SoftDeleteAsync(default!, default!, default);
        await _audit.DidNotReceiveWithAnyArgs().WriteSecurityEventAsync(default!, default);
        await _scheduling.DidNotReceiveWithAnyArgs().UnscheduleAsync(default!, default!, default);
    }

    private sealed class FakeProvider : ISourceDeleteBlockerProvider
    {
        public List<SourceDeleteImpactGroup> Groups { get; } = [];

        public Dictionary<string, long> Counts { get; } = [];

        public List<SourceDeleteBlocker> Blocks { get; } = [];

        public List<SourceDeleteImpactItem> Running { get; } = [];

        public Action? OnContribute { get; set; }

        public Task ContributeAsync(SourceDeleteImpactBuilder impact, CancellationToken ct)
        {
            OnContribute?.Invoke();
            foreach (var group in Groups)
            {
                impact.AddGroup(group.Kind, group.Items, group.Count);
            }

            foreach (var (key, value) in Counts)
            {
                impact.AddCount(key, value);
            }

            foreach (var block in Blocks)
            {
                impact.Block(block.Key, block.Items);
            }

            foreach (var item in Running)
            {
                impact.Busy(item);
            }

            return Task.CompletedTask;
        }
    }
}
