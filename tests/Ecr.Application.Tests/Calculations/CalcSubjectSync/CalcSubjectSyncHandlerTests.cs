using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>
/// ✎ integ-calc-pi-1 (AC-3): синк потоку — діапазон із проєктів, водяний знак лише разом із записом, прогін лише змінених
/// відкритих періодів.
/// </summary>
public sealed class CalcSubjectSyncHandlerTests
{
    private const int SubjectId = 5;
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    private static readonly CalcSubjectInfo Subject = new(
        SubjectId, "STREAM_A", "Stream A", 2, "SRC", ExternalTransport.PiSqlClient, string.Empty, ["EventId"], null, 3, "M",
        CalcSubjectGrain.Event, null, true) { SourceEntityId = 9 };

    private static readonly CalcSubjectStreamSettings Stream = new(
        9, "EventId", "Modified", null, null, null, null, CalcSubjectUnpackKind.None, null, null, false, null);

    private static readonly CalcSubjectProjectLink Project2026 = new(
        1, "P26", new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), "UTC", 0, 0, 0, []);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Збій_читання_не_рухає_водяний_знак_і_пише_Failed()
    {
        var (handler, store, source, jobs) = Create();
        source.Failure = new InvalidOperationException("RTQP timeout");

        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.SyncAsync(SubjectId, null, default));

        await store.DidNotReceiveWithAnyArgs().CommitSyncAsync(default!, default);
        await store.Received(1).RecordSyncFailureAsync(SubjectId, "RTQP timeout", Now, Arg.Any<CancellationToken>());
        await jobs.DidNotReceiveWithAnyArgs().EnqueueCoalescedAsync<ICalcSubjectRunJob>(default!, default, default, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Записує_дельту_з_новим_водяним_знаком_і_ставить_лише_відкриті_змінені_періоди()
    {
        var (handler, store, source, jobs) = Create();
        store.ApprovedPeriodsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(new HashSet<int> { 202602 });
        source.Ids = ["E1", "E2", "E3"];
        source.Rows =
        [
            ["E1", new DateTime(2026, 3, 5, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 3, 6, 0, 0, 0, DateTimeKind.Utc), 1m],
            ["E2", new DateTime(2026, 2, 5, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 3, 7, 0, 0, 0, DateTimeKind.Utc), 2m],
            ["E3", new DateTime(2026, 4, 5, 0, 0, 0, DateTimeKind.Utc), null, 3m],
        ];
        CalcSubjectSyncWrite? written = null;
        await store.CommitSyncAsync(Arg.Do<CalcSubjectSyncWrite>(w => written = w), Arg.Any<CancellationToken>());

        var result = await handler.SyncAsync(SubjectId, 7, default);

        Assert.NotNull(written);
        Assert.Equal(["E1", "E3"], written!.Upserts.Select(u => u.RowKey)); // E2 — погоджений лютий: лише проблема
        Assert.Equal("E2", Assert.Single(written.Conflicts).RowKey);
        Assert.Equal(new DateTime(2026, 3, 7, 0, 0, 0, DateTimeKind.Utc), written.Watermark);
        Assert.Equal(SyncRange.Signature(SyncRange.Union([Project2026])), written.RangeSignature);
        Assert.Equal([202603, 202604], result.EnqueuedPeriods);
        await jobs.Received(1).EnqueueCoalescedAsync<ICalcSubjectRunJob>(
            CalcSubjectService.TargetKey(SubjectId, 202603), Arg.Any<CalcSubjectRunRequest>(), Arg.Any<CancellationToken>(), 7);
        await jobs.DidNotReceive().EnqueueCoalescedAsync<ICalcSubjectRunJob>(
            CalcSubjectService.TargetKey(SubjectId, 202602), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());
        Assert.Equal(new SyncInterval(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            new SyncInterval((DateTime)source.LastParameters!["PeriodStart"]!, (DateTime)source.LastParameters["PeriodEnd"]!));
        Assert.False(source.LastParameters.ContainsKey("Modified")); // першого синку — без водяного знаку
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Водяний_знак_діє_лише_доки_діапазон_той_самий()
    {
        var (handler, store, source, _) = Create();
        var mark = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var signature = SyncRange.Signature(SyncRange.Union([Project2026]));
        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns(new CalcSubjectSyncStateInfo(signature, mark, null, null, "Succeeded", 0, 0, 0, 0, 0, null));

        await handler.SyncAsync(SubjectId, null, default);
        Assert.Equal(mark, source.LastParameters!["Modified"]);

        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns(new CalcSubjectSyncStateInfo("other-range", mark, null, null, "Succeeded", 0, 0, 0, 0, 0, null));
        await handler.SyncAsync(SubjectId, null, default);
        Assert.False(source.LastParameters!.ContainsKey("Modified"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Зникла_подія_видаляється_а_її_відкритий_період_перераховується()
    {
        var (handler, store, source, jobs) = Create();
        source.Ids = ["E1", "E2"];
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(
        [
            new CalcSubjectRowHead("E1", "E1", new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), 202603, "x"),
            new CalcSubjectRowHead("E2", "E2", new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), 202603, "x"),
            new CalcSubjectRowHead("E9", "E9", new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), 202605, "x"),
            new CalcSubjectRowHead("OLD", "E0", new DateTime(2020, 5, 1, 0, 0, 0, DateTimeKind.Utc), 202005, "x"), // поза діапазоном
        ]);
        CalcSubjectSyncWrite? written = null;
        await store.CommitSyncAsync(Arg.Do<CalcSubjectSyncWrite>(w => written = w), Arg.Any<CancellationToken>());

        var result = await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal(["E9"], written!.DeleteKeys);
        Assert.True(written.Reconciled);
        Assert.Equal(2, written.SourceRows);
        Assert.Equal([202605], result.EnqueuedPeriods);
        await jobs.Received(1).EnqueueCoalescedAsync<ICalcSubjectRunJob>(
            CalcSubjectService.TargetKey(SubjectId, 202605), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Без_проєктів_нічого_не_читає_і_не_видаляє()
    {
        var (handler, store, source, _) = Create(links: []);
        CalcSubjectSyncWrite? written = null;
        await store.CommitSyncAsync(Arg.Do<CalcSubjectSyncWrite>(w => written = w), Arg.Any<CancellationToken>());

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Null(source.LastParameters);
        Assert.Empty(written!.DeleteKeys);
        Assert.Equal(string.Empty, written.RangeSignature);
    }

    private static (CalcSubjectSyncHandler Handler, ICalcSubjectSyncStore Store, FakeView Source, IBackgroundJobScheduler Jobs) Create(
        IReadOnlyList<CalcSubjectProjectLink>? links = null)
    {
        var store = Substitute.For<ICalcSubjectSyncStore>();
        store.FindStreamAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns(new CalcSubjectStreamConfig(Subject, "View_A", Stream, [], links ?? [Project2026]));
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns([]);
        store.ApprovedPeriodsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(new HashSet<int>());
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(Now);
        var source = new FakeView();
        return (new CalcSubjectSyncHandler(store, [source], [source], jobs, clock), store, source, jobs);
    }

    /// <summary>Вʼюха-підробка: колонки EventId, StartTime, Modified, Value.</summary>
    private sealed class FakeView : IExternalTableSource, IExternalEventIdSource
    {
        public IReadOnlyList<object?[]> Rows { get; set; } = [];

        public IReadOnlyCollection<string> Ids { get; set; } = [];

        public Exception? Failure { get; set; }

        public IReadOnlyDictionary<string, object?>? LastParameters { get; private set; }

        public ExternalTransport Transport => ExternalTransport.PiSqlClient;

        public string DefaultRangeColumn => "StartTime";

        public Task<ExternalTable> ReadTableAsync(int dataSourceId, string queryKey, string? fallbackQuery, int maxRows, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<ExternalTable> ReadTableAsync(
            int dataSourceId, string queryKey, string? fallbackQuery, IReadOnlyDictionary<string, object?> parameters, int maxRows,
            CancellationToken ct)
        {
            LastParameters = parameters;
            if (Failure is not null)
            {
                throw Failure;
            }

            return Task.FromResult(new ExternalTable(["EventId", "StartTime", "Modified", "Value"], [.. Rows], false));
        }

        public Task<ExternalEventIds> ReadEventIdsAsync(
            int dataSourceId, string view, string idColumn, string rangeColumn, DateTime fromUtc, DateTime toUtc, int maxIds, CancellationToken ct)
            => Task.FromResult(new ExternalEventIds(Ids, false));

        public string ViewQuery(string view, string rangeColumn, string? modifiedColumn) => "SELECT * FROM " + view;
    }
}
