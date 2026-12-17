using Ecr.Application.Ports;
using Ecr.Application.Sources.Deletion;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Sources;

/// <summary>
/// L-рев'ю #1300 (раунд 2): задача стирання. HIGH-1 — перед порцією та сама перевірка блоків, що й при видаленні; блок
/// зупиняє стирання з подією журналу <c>SourceObjectPurgeBlocked</c> і без «стерто». MED-4 — замок синку джерела й «зайнято».
/// LOW — друге стирання вже стертого не пише другої події.
/// </summary>
/// <remarks>
/// Мутації (AC-R): (1) у <see cref="SourceDeletionPurgeHandler.GuardAsync"/> повернути <c>null</c> — червоніє
/// <c>Блок_під_час_стирання_*</c>; (2) прибрати перевірку <c>Finished</c> — червоніє <c>Друге_стирання_*</c>.
/// </remarks>
public sealed class SourceDeletionPurgeHandlerTests
{
    private const int DeletionId = 301;
    private const int SourceId = 5;
    private static readonly DateTime Now = new(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);

    private readonly ISourceDeletionStore _store = Substitute.For<ISourceDeletionStore>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly ICalcSubjectViewGenerator _views = Substitute.For<ICalcSubjectViewGenerator>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly ICalcSubjectSourceLock _lock = Substitute.For<ICalcSubjectSourceLock>();
    private readonly IJobProgress _progress = Substitute.For<IJobProgress>();
    private readonly BlockerProvider _blocker = new();
    private readonly BusyProvider _busy = new();

    private readonly SourceDeletionScope _scope = new(
        SourceDeletionKind.SourceEntity, 41, "ANY_VIEW", "Any view", "v1", SourceId, [41], [77], DateTime.UtcNow);

    public SourceDeletionPurgeHandlerTests()
    {
        _clock.UtcNow.Returns(Now);
        _store.DueAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns([DeletionId]);
        _store.ScopeOfDeletionAsync(DeletionId, Arg.Any<CancellationToken>()).Returns(_scope);
        _lock.TryEnterAsync(SourceId, Arg.Any<CancellationToken>()).Returns(Substitute.For<IAsyncDisposable>());

        // Сховище кличе перевірку так само, як справжнє: блок → зупинка, інакше — кінець.
        _store.PurgeStepAsync(DeletionId, Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<SourcePurgeGuard>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var blocked = await call.Arg<SourcePurgeGuard>()(_scope, call.Arg<CancellationToken>());
                return blocked is not null
                    ? new SourcePurgeStep(0, null, false, 0, [], 9, blocked, BlockedNow: true)
                    : new SourcePurgeStep(0, null, true, 12, [77], 9, Finished: true);
            });
    }

    private SourceDeletionPurgeHandler Handler()
        => new(_store, _clock, new SourceDeletionPolicy(30, 100), _views, _audit, [_blocker, _busy], _lock);

    [Fact]
    [Trait("Requirement", "SRC-DEL-AC-2")]
    public async Task Блок_під_час_стирання_зупиняє_з_подією_журналу_і_без_стерто()
    {
        _blocker.Blocks.Add(new SourceDeleteBlocker(SourceDeleteKeys.Approved, [new("DOC-1", null, "Approved", "202602")]));

        await Handler().RunAsync(new SourceDeletionPurgeRequest(DeletionId), _progress, CancellationToken.None);

        await _audit.Received(1).WriteSecurityEventAsync(
            Arg.Is<SecurityEventRecord>(e => e.EventType == SourceDeleteKeys.PurgeBlockedEvent && e.DetailsJson!.Contains("DOC-1")),
            Arg.Any<CancellationToken>());
        await _audit.DidNotReceive().WriteSecurityEventAsync(
            Arg.Is<SecurityEventRecord>(e => e.EventType == SourceDeleteKeys.PurgedEvent), Arg.Any<CancellationToken>());
        await _views.DidNotReceiveWithAnyArgs().GenerateAsync(default, default);
    }

    [Fact]
    [Trait("Requirement", "SRC-DEL-AC-2")]
    public async Task Без_блоку_стирає_і_пише_одну_подію_стерто()
    {
        await Handler().RunAsync(new SourceDeletionPurgeRequest(DeletionId), _progress, CancellationToken.None);

        await _audit.Received(1).WriteSecurityEventAsync(
            Arg.Is<SecurityEventRecord>(e => e.EventType == SourceDeleteKeys.PurgedEvent), Arg.Any<CancellationToken>());
        await _views.Received(1).GenerateAsync(null, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Requirement", "SRC-DEL-AC-2")]
    public async Task Друге_стирання_вже_стертого_без_другої_події()
    {
        _store.PurgeStepAsync(DeletionId, Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<SourcePurgeGuard>(), Arg.Any<CancellationToken>())
            .Returns(new SourcePurgeStep(0, null, true, 12, [77], 9, Finished: false));

        await Handler().RunAsync(new SourceDeletionPurgeRequest(DeletionId), _progress, CancellationToken.None);

        await _audit.DidNotReceiveWithAnyArgs().WriteSecurityEventAsync(default!, default);
    }

    [Fact]
    [Trait("Requirement", "SRC-DEL-AC-2")]
    public async Task Замок_синку_джерела_зайнятий_стирання_чекає_наступного_проходу()
    {
        _lock.TryEnterAsync(SourceId, Arg.Any<CancellationToken>()).Returns((IAsyncDisposable?)null);

        await Handler().RunAsync(new SourceDeletionPurgeRequest(DeletionId), _progress, CancellationToken.None);

        await _store.DidNotReceiveWithAnyArgs().PurgeStepAsync(default, default, default, default!, default);
    }

    [Fact]
    [Trait("Requirement", "SRC-DEL-AC-2")]
    public async Task Іде_синк_чи_розрахунок_обсягу_стирання_чекає_наступного_проходу()
    {
        _busy.Running.Add(new SourceDeleteImpactItem("ANY_STREAM", null, "Running", null));

        await Handler().RunAsync(new SourceDeletionPurgeRequest(DeletionId), _progress, CancellationToken.None);

        await _store.DidNotReceiveWithAnyArgs().PurgeStepAsync(default, default, default, default!, default);
    }

    private sealed class BlockerProvider : ISourceDeleteBlockerProvider
    {
        public List<SourceDeleteBlocker> Blocks { get; } = [];

        public Task ContributeAsync(SourceDeleteImpactBuilder impact, CancellationToken ct)
        {
            foreach (var block in Blocks)
            {
                impact.Block(block.Key, block.Items);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class BusyProvider : ISourceDeleteBusyProvider
    {
        public List<SourceDeleteImpactItem> Running { get; } = [];

        public Task ContributeAsync(SourceDeleteImpactBuilder impact, CancellationToken ct)
        {
            foreach (var item in Running)
            {
                impact.Busy(item);
            }

            return Task.CompletedTask;
        }
    }
}
