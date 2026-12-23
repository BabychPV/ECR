using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Tests.Integration;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>
/// ✎ SRC-6 (аудит джерел 2026-12): перегляд вʼюхи й перевірка запиту потоку розрахунку читають PI з межею очікування і в
/// межах стелі <see cref="SourceReadGate"/> — як майстер «Add PI data», — а не тримають потік пулу, доки драйвер не поверне
/// керування.
/// </summary>
/// <remarks>
/// Мутація: <c>BoundedAsync</c> сервісу читає напряму (<c>read(ct)</c>, як до фіксу) — червоніють обидва тести.
/// </remarks>
public sealed class CalcSubjectStreamPreviewBoundTests
{
    private const int UserId = 3;
    private const int SourceId = 2;
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Джерело_що_мовчить_дає_503_за_межею_а_місце_звільняє_сирота()
    {
        // One thread is blocked on purpose, as a real driver does: the gate must not read on the caller's thread.
        using var driver = new ManualResetEventSlim(false);
        var view = new HangingView(() =>
        {
            driver.Wait(HangGuard, CancellationToken.None);
            return Task.CompletedTask;
        });
        var time = new ManualTimeProvider();
        var policy = new SourceCatalogPolicy(TimeSpan.FromSeconds(10)) { Time = time };
        var gate = new SourceReadGate();
        var service = Create(view, policy, gate);

        var reading = service.PreviewAsync(SourceId, "V", null, null, null, default);
        await WaitUntilAsync(() => view.Calls == 1);
        time.Advance(SourceObjectCatalogHandler.MinPreviewTimeout - TimeSpan.FromTicks(1));
        Assert.False(reading.IsCompleted);
        time.Advance(TimeSpan.FromTicks(1));

        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => reading.WaitAsync(HangGuard));
        Assert.Equal("ECR-INT-0503", refused.ErrorCode);
        Assert.Equal(CalcSubjectStreamService.PreviewTimeoutKey, refused.Details!["messageKey"]);
        Assert.Equal(1, gate.HeldBy(UserId));

        driver.Set();
        await WaitUntilAsync(() => gate.FreeReads == SourceReadGate.DefaultMaxReads);
        Assert.Equal(0, gate.HeldBy(UserId));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Понад_стелю_користувача_503_одразу_без_звернення_до_джерела()
    {
        // Pending tasks, not blocked threads, and a clock that nobody moves: under load a real limit of 10 s could refuse the
        // held reads, and the threads they block would be missing in the pool.
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var view = new HangingView(() => source.Task);
        var gate = new SourceReadGate();
        var service = Create(view, new SourceCatalogPolicy(TimeSpan.FromSeconds(10)) { Time = new ManualTimeProvider() }, gate);

        var held = Enumerable.Range(0, SourceReadGate.DefaultMaxReadsPerUser)
            .Select(_ => service.PreviewAsync(SourceId, "V", null, null, null, default))
            .ToList();
        await WaitUntilAsync(() => view.Calls == SourceReadGate.DefaultMaxReadsPerUser);

        var busy = await Assert.ThrowsAsync<BusinessRuleException>(
            () => service.PreviewAsync(SourceId, "V", null, null, null, default).WaitAsync(HangGuard));
        Assert.Equal(CalcSubjectStreamService.PreviewBusyKey, busy.Details!["messageKey"]);
        Assert.Equal(SourceReadGate.DefaultMaxReadsPerUser, view.Calls);

        source.SetResult();
        await Task.WhenAll(held).WaitAsync(HangGuard);
        Assert.Equal(SourceReadGate.DefaultMaxReads, gate.FreeReads);
    }

    private static CalcSubjectStreamService Create(HangingView view, SourceCatalogPolicy policy, SourceReadGate gate)
    {
        var admin = Substitute.For<ICalcSubjectStreamAdminStore>();
        admin.FindTransportAsync(SourceId, Arg.Any<CancellationToken>()).Returns((ExternalTransport?)ExternalTransport.PiSqlClient);

        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = UserId }
                .Permission(CalcSubjectStreamService.ManagePermission)
                .Permission(CalcSubjectService.ViewPermission)
                .Permission(CalcSubjectStreamService.SourceBindingPermission)
                .Build());
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(new DateTime(2026, 12, 11, 0, 0, 0, DateTimeKind.Utc));
        return new CalcSubjectStreamService(
            admin, Substitute.For<ICalcSubjectSyncStore>(), [view], [view], access, user, Substitute.For<IBackgroundJobScheduler>(), clock,
            catalogPolicy: policy, readGate: gate);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow + HangGuard;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "умова не настала за межу тесту");
            await Task.Delay(10);
        }
    }

    /// <summary>A source that is silent until the test lets it answer, and deaf to the token, as ODBC PI SQL Client on a half-open socket.</summary>
    private sealed class HangingView(Func<Task> untilAnswer) : IExternalTableSource, IExternalEventIdSource
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        public ExternalTransport Transport => ExternalTransport.PiSqlClient;

        public string DefaultRangeColumn => "StartTime";

        public Task<ExternalTable> ReadTableAsync(int dataSourceId, string queryKey, string? fallbackQuery, int maxRows, CancellationToken ct)
            => throw new NotSupportedException();

        public async Task<ExternalTable> ReadTableAsync(
            int dataSourceId, string queryKey, string? fallbackQuery, IReadOnlyDictionary<string, object?> parameters, int maxRows,
            CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            await untilAnswer().ConfigureAwait(false);
            return new ExternalTable(["EFID"], [], false);
        }

        public string ViewQuery(string view, string rangeColumn, string? modifiedColumn) => "VIEW " + view;

        public Task<bool> HasQueryOverrideAsync(int dataSourceId, string queryKey, CancellationToken ct) => Task.FromResult(false);
    }
}
