using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Projects.Archive;
using Ecr.Application.Security;
using Ecr.Domain.Errors;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Projects;

/// <summary>
/// ✎ integ-archive-test-trigger (рішення власника 16.12): ручний запуск нічного диригента перенесення — лише тестові стенди,
/// за ключем конфігурації; право <c>System.RunJob</c>; 409, поки диригент іде.
/// </summary>
public sealed class ArchiveTransferManualRunTests
{
    private const int Operator = 91;

    private static readonly DateTime Now = new(2026, 12, 16, 14, 0, 0, DateTimeKind.Utc);

    private readonly IBackgroundJobScheduler _jobs = Substitute.For<IBackgroundJobScheduler>();
    private readonly IMaintenanceWindow _window = Substitute.For<IMaintenanceWindow>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly List<JobSummary> _queue = [];
    private SecurityEventRecord? _recorded;
    private object? _payload;

    public ArchiveTransferManualRunTests()
    {
        _user.UserId.Returns(Operator);
        Grant(ArchiveTransferManualRunHandler.Permission);
        _window.ReadAsync(Arg.Any<CancellationToken>()).Returns((MaintenanceWindowStatus?)null);
        _audit.WriteSecurityEventAsync(Arg.Do<SecurityEventRecord>(e => _recorded = e), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        _jobs.EnqueueCoalescedAsync<IArchiveTransferJob>(Arg.Any<string>(), Arg.Do<object?>(p => _payload = p), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns("IArchiveTransferJob-new");
        _jobs.ListRecentAsync(Arg.Any<JobListFilter>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<JobSummary>)_queue
                .Where(j => string.Equals(j.State, ((JobListFilter)call[0]).State, StringComparison.Ordinal)).ToList());
    }

    [Fact]
    public void Ключі_конфігурації_типово_вимкнено_стиснутий_розклад_2_хв()
    {
        var off = ArchiveTransferManualRunOptions.Read(_ => null);
        Assert.False(off.Enabled);
        Assert.Equal(TimeSpan.FromSeconds(30), off.AnnounceLead);
        Assert.Equal(TimeSpan.FromMinutes(2), off.DrainTimeout);

        var on = ArchiveTransferManualRunOptions.Read(key => key switch
        {
            ArchiveTransferManualRunOptions.EnabledKey => "true",
            ArchiveTransferManualRunOptions.AnnounceSecondsKey => "5",
            ArchiveTransferManualRunOptions.DrainSecondsKey => "45",
            _ => null,
        });
        Assert.True(on.Enabled);
        Assert.Equal(TimeSpan.FromSeconds(5), on.AnnounceLead);
        Assert.Equal(TimeSpan.FromSeconds(45), on.DrainTimeout);
        Assert.Equal("Testing:ArchiveTransferManualRun", ArchiveTransferManualRunOptions.EnabledKey);
    }

    [Fact]
    public async Task Вимкнено_нічого_не_ставиться()
    {
        var handler = Handler(enabled: false);

        Assert.False(handler.Enabled);
        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.HandleAsync(CancellationToken.None));
        await _jobs.DidNotReceiveWithAnyArgs().EnqueueCoalescedAsync<IArchiveTransferJob>(default!, default, default, default);
    }

    [Fact]
    public async Task Без_права_System_RunJob_403_і_нічого_не_ставиться()
    {
        Grant("System.ViewHealth");

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(() => Handler().HandleAsync(CancellationToken.None));

        Assert.Contains("System.RunJob", denied.Message, StringComparison.Ordinal);
        await _jobs.DidNotReceiveWithAnyArgs().EnqueueCoalescedAsync<IArchiveTransferJob>(default!, default, default, default);
    }

    [Fact]
    public async Task Ставить_диригент_маркером_з_manual_і_пише_подію_безпеки()
    {
        var jobId = await Handler().HandleAsync(CancellationToken.None);

        Assert.Equal("IArchiveTransferJob-new", jobId);
        await _jobs.Received(1).EnqueueCoalescedAsync<IArchiveTransferJob>(Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Operator);
        var request = ArchiveTransferRunRequest.Parse(_payload);
        Assert.True(request.Manual);
        Assert.Equal(Operator, request.RequestedBy);

        // Payload переживає серіалізацію черги в базі (JSON-рядок) — і null лишається нічним запуском.
        Assert.True(ArchiveTransferRunRequest.Parse(JsonSerializer.Serialize(_payload)).Manual);
        Assert.False(ArchiveTransferRunRequest.Parse(null).Manual);

        Assert.NotNull(_recorded);
        Assert.Equal(ArchiveTransferManualRunHandler.EventType, _recorded.EventType);
        Assert.Equal(Operator, _recorded.ChangedByUserId);
        var details = JsonDocument.Parse(_recorded.DetailsJson!).RootElement;
        Assert.Equal(jobId, details.GetProperty("jobId").GetString());
        Assert.True(details.GetProperty("manual").GetBoolean());
        Assert.Equal(120, details.GetProperty("drainSeconds").GetInt32());
    }

    [Theory]
    [InlineData(MaintenanceWindowState.Announced)]
    [InlineData(MaintenanceWindowState.Paused)]
    public async Task Вікно_обслуговування_вже_є_409(MaintenanceWindowState state)
    {
        _window.ReadAsync(Arg.Any<CancellationToken>())
            .Returns(new MaintenanceWindowStatus(state, 2025, Now, Now.AddHours(4)));

        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => Handler().HandleAsync(CancellationToken.None));

        Assert.Equal(ErrorCodes.JobStateConflict, refused.ErrorCode);
        Assert.Equal("err.ECR-JOB-0409.archiveTransferRunning", refused.Details!["messageKey"]);
        await _jobs.DidNotReceiveWithAnyArgs().EnqueueCoalescedAsync<IArchiveTransferJob>(default!, default, default, default);
    }

    [Fact]
    public async Task Прострочене_вікно_не_заважає()
    {
        _window.ReadAsync(Arg.Any<CancellationToken>())
            .Returns(new MaintenanceWindowStatus(MaintenanceWindowState.Paused, 2025, Now.AddHours(-5), Now.AddMinutes(-1)));

        Assert.Equal("IArchiveTransferJob-new", await Handler().HandleAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("Ecr.Infrastructure.Jobs.ArchiveTransferJob", "Running")]
    [InlineData("Ecr.Application.Ports.IArchiveTransferJob", "Queued")]
    public async Task Диригент_у_черзі_чи_виконується_409(string code, string state)
    {
        _queue.Add(new JobSummary("busy-1", code, state, 0, Now, Now));

        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => Handler().HandleAsync(CancellationToken.None));

        Assert.Equal(ErrorCodes.JobStateConflict, refused.ErrorCode);
        Assert.Contains("busy-1", refused.Message, StringComparison.Ordinal);
        await _jobs.DidNotReceiveWithAnyArgs().EnqueueCoalescedAsync<IArchiveTransferJob>(default!, default, default, default);
    }

    [Fact]
    public void Обидва_коди_задачі_впізнаються()
    {
        Assert.True(ArchiveTransferManualRunHandler.IsArchiveTransferCode(typeof(IArchiveTransferJob).FullName));
        Assert.True(ArchiveTransferManualRunHandler.IsArchiveTransferCode("Ecr.Infrastructure.Jobs.ArchiveTransferJob"));
        Assert.False(ArchiveTransferManualRunHandler.IsArchiveTransferCode("Ecr.Infrastructure.Jobs.ArchiveJob"));
    }

    private ArchiveTransferManualRunHandler Handler(bool enabled = true) => new(
        enabled ? ArchiveTransferManualRunOptions.Disabled with { Enabled = true } : ArchiveTransferManualRunOptions.Disabled,
        _jobs, _window, _access, _user, _audit, new TestClock(Now));

    private void Grant(params string[] permissions)
    {
        var builder = new AccessBuilder { UserId = Operator };
        foreach (var permission in permissions)
        {
            builder = builder.Permission(permission);
        }

        _access.BuildProfileAsync(Operator, Arg.Any<CancellationToken>()).Returns(builder.Build());
    }
}
