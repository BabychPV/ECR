// tests/Ecr.Application.Tests/Projects/ProjectArchiveSettingsTests.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Projects.Archive;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Projects;

/// <summary>
/// ✎ project-window (етап 7, порція 2, P1): системні перемикачі архіву — типові, коли рядка немає (обидва УВІМКНЕНІ —
/// рішення власника 15.12, П2 і автопозначка), запис лише зміненого ключа, журнал, право.
/// </summary>
/// <remarks>
/// Мутації (локально): <see cref="ProjectArchiveSettings.ParseTransferEnabled"/> → «лише 1 вмикає» — червоні тести типових;
/// ✎ 15.12: <see cref="ProjectAutoArchiveRunner.ParseEnabled"/> назад на «лише 1 вмикає» — червоні тести типових тут і в
/// <c>ArchiveReadinessTests</c>;
/// прибрати <c>PermissionCheck.RequireAsync</c> із <c>SaveAsync</c> — червоний тест права; писати обидва ключі завжди —
/// червоний тест «рядок перенесення не з'являється».
/// </remarks>
public sealed class ProjectArchiveSettingsTests
{
    private static readonly DateTime Now = new(2026, 12, 15, 9, 0, 0, DateTimeKind.Utc);

    private readonly IProjectWindowStore _store = Substitute.For<IProjectWindowStore>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly Dictionary<string, string> _rows = [];

    public ProjectArchiveSettingsTests()
    {
        _clock.UtcNow.Returns(Now);
        _user.UserId.Returns(9);
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));
        Allow(ProjectArchiveSettingsHandlers.Permission);
        _store.ReadSettingAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => _rows.TryGetValue(call.ArgAt<string>(0), out var value) ? value : null);
        _store.WriteSettingAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _rows[call.ArgAt<string>(0)] = call.ArgAt<string>(1);
                return Task.CompletedTask;
            });
    }

    private void Allow(params string[] permissions)
    {
        var builder = new AccessBuilder { UserId = 9 };
        foreach (var permission in permissions)
        {
            builder.Permission(permission);
        }

        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(builder.Build());
    }

    private ProjectArchiveSettingsHandlers Handler() => new(_store, _access, _user, _uow, _audit, _clock);

    [Theory]
    [Trait("Requirement", "project-window")]
    [InlineData(null, null, true, true)]            // рядків немає: обидва увімкнені (рішення власника 15.12)
    [InlineData("1", "0", true, false)]
    [InlineData("0", "1", false, true)]
    [InlineData("true", "false", true, false)]
    [InlineData("false", null, false, true)]
    [InlineData("so-so", "so-so", true, true)]      // зіпсоване значення — типове
    public async Task Чинні_значення_рядка_немає_обидва_увімкнені(
        string? autoMark, string? transfer, bool expectedAutoMark, bool expectedTransfer)
    {
        if (autoMark is not null)
        {
            _rows[ProjectArchiveSettings.AutoMarkKey] = autoMark;
        }

        if (transfer is not null)
        {
            _rows[ProjectArchiveSettings.TransferEnabledKey] = transfer;
        }

        var view = await Handler().GetAsync(CancellationToken.None);

        Assert.Equal(new ProjectArchiveSettingsView(expectedAutoMark, expectedTransfer), view);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public void Ключі_ті_самі_що_читають_автопозначка_й_диригент()
    {
        Assert.Equal("Projects.Archive.AutoMark", ProjectArchiveSettings.AutoMarkKey);
        Assert.Equal(ProjectAutoArchiveRunner.EnabledKey, ProjectArchiveSettings.AutoMarkKey);
        Assert.Equal("Projects.Archive.Transfer.Enabled", ProjectArchiveSettings.TransferEnabledKey);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Вимкнення_автопозначки_пише_лише_її_ключ_рядок_перенесення_не_зявляється()
    {
        var saved = await Handler().SaveAsync(new SaveProjectArchiveSettingsRequest(false, true), CancellationToken.None);

        Assert.Equal(new ProjectArchiveSettingsView(false, true), saved);
        Assert.Equal(new Dictionary<string, string> { [ProjectArchiveSettings.AutoMarkKey] = "0" }, _rows);
        await _store.Received(1).WriteSettingAsync(
            ProjectArchiveSettings.AutoMarkKey, "0", Arg.Any<string>(), 9, Now, Arg.Any<CancellationToken>());
        await _audit.Received(1).WriteSecurityEventAsync(
            Arg.Is<SecurityEventRecord>(e => e.EventType == ProjectArchiveSettingsHandlers.UpdatedEventType
                && e.DetailsJson!.Contains("\"autoMark\":false", StringComparison.Ordinal)
                && e.DetailsJson.Contains("\"previousAutoMark\":true", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
        await _uow.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Вимкнення_перенесення_пише_нуль_а_null_значення_не_змінює()
    {
        _rows[ProjectArchiveSettings.AutoMarkKey] = "0";

        var saved = await Handler().SaveAsync(new SaveProjectArchiveSettingsRequest(null, false), CancellationToken.None);

        Assert.Equal(new ProjectArchiveSettingsView(false, false), saved);
        Assert.Equal("0", _rows[ProjectArchiveSettings.TransferEnabledKey]);
        Assert.Equal("0", _rows[ProjectArchiveSettings.AutoMarkKey]);
        await _store.DidNotReceive().WriteSettingAsync(
            ProjectArchiveSettings.AutoMarkKey, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        Assert.False((await Handler().GetAsync(CancellationToken.None)).TransferEnabled);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Без_змін_нічого_не_пишеться_і_журналу_немає()
    {
        var saved = await Handler().SaveAsync(new SaveProjectArchiveSettingsRequest(true, true), CancellationToken.None);

        Assert.Equal(new ProjectArchiveSettingsView(true, true), saved);
        Assert.Empty(_rows);
        await _audit.DidNotReceive().WriteSecurityEventAsync(Arg.Any<SecurityEventRecord>(), Arg.Any<CancellationToken>());
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Без_глобального_Project_Manage_відмова_і_нічого_не_записано()
    {
        Allow("Security.ManageUsers", "Document.View");

        await Assert.ThrowsAsync<AccessDeniedException>(() => Handler().GetAsync(CancellationToken.None));
        await Assert.ThrowsAsync<AccessDeniedException>(
            () => Handler().SaveAsync(new SaveProjectArchiveSettingsRequest(true, false), CancellationToken.None));

        Assert.Empty(_rows);
        await _audit.DidNotReceive().WriteSecurityEventAsync(Arg.Any<SecurityEventRecord>(), Arg.Any<CancellationToken>());
    }
}
