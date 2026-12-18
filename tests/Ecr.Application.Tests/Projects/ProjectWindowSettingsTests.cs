// tests/Ecr.Application.Tests/Projects/ProjectWindowSettingsTests.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Projects;

/// <summary>
/// ✎ project-window (етап 2): зміна системного типового зміщення вікна — відмова через ширший шаблон, журнал проєктів,
/// число яких зафіксовано, обов'язкова причина; станів періодів дія не веде.
/// </summary>
/// <remarks>
/// Тут — на підмінах: системне типове одне на всю спільну тестову базу. Що ловлять: не кидати <c>Wider</c> — червоний
/// тест ширшого шаблону; не писати <c>WriteStructureChangeAsync</c> у фіксації — червоний тест журналу; повернути
/// наздоганяння станів у цю дію — червоний тест «станів не веде».
/// </remarks>
public sealed class ProjectWindowSettingsTests
{
    private static readonly DateTime Now = new(2026, 2, 10, 9, 0, 0, DateTimeKind.Utc);

    private readonly IProjectWindowStore _store = Substitute.For<IProjectWindowStore>();
    private readonly IProjectWindowDefaults _defaults = Substitute.For<IProjectWindowDefaults>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly List<Project> _projects = [];
    private readonly List<ProjectTemplateWindowRow> _templates = [];

    public ProjectWindowSettingsTests()
    {
        _clock.UtcNow.Returns(Now);
        _user.UserId.Returns(9);
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }
                .Permission(ProjectWindowSettingsHandlers.Permission)
                .Grant(ResourceKind.Project, 10, GrantLevel.Read)
                .Grant(ResourceKind.Project, 11, GrantLevel.Read)
                .Build());

        // Рядків налаштувань немає: чинне типове — вбудовані 90 днів, перемикач увімкнено.
        _store.ReadSettingAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((string?)null);
        _store.ListInheritingProjectsAsync(Arg.Any<CancellationToken>()).Returns(_ => _projects);
        _store.ListInheritingTemplateOffsetsAsync(Arg.Any<CancellationToken>()).Returns(_ => _templates);
    }

    private ProjectWindowSettingsHandlers Handler()
        => new(_store, _defaults, _access, _user, _uow, _audit, _clock);

    /// <summary>Проєкт 2026 року «як у системі» з календарем; збережені стани періодів — початкові (відстають від годинника).</summary>
    private Project Arrange(int id, bool activate = true)
    {
        var project = ProjectBuilder.Project(timeZoneId: "UTC", id: id);
        ProjectBuilder.Attach(
            project,
            Ecr.Domain.Services.PeriodCalendar.Build(project, ProjectBuilder.Policy(), TimeZoneInfo.Utc, []));
        if (activate)
        {
            project.Activate(Now);
        }

        _projects.Add(project);
        return project;
    }

    /// <summary>
    /// Рухаються лише проєкти, рік яких не завершився, а вікно діє на стани тільки після кінця року: зміна числа сама
    /// станів не зрушує, а переходи від годинника — справа задачі станів, не адміністратора.
    /// </summary>
    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Проєкти_що_рухаються_зсувають_вікно_а_станів_періодів_дія_не_веде()
    {
        var active = Arrange(10);
        Arrange(11, activate: false);
        var statesBefore = active.Periods.Select(p => p.State).ToList();
        var up = ProjectWindowSettings.DefaultOffsetDays + 15; // вікно ширшає на 15 днів від типового

        var preview = await Handler().PreviewAsync(new ProjectWindowSettingsInput(up), CancellationToken.None);
        var saved = await Handler().SaveAsync(new SaveProjectWindowSettingsRequest(up, null, "Наказ 7"), CancellationToken.None);

        Assert.Equal([10, 11], saved.Moving.Select(m => m.ProjectId));
        Assert.Equal(preview.Moving, saved.Moving);
        Assert.All(saved.Moving, m => Assert.Equal(m.WindowEndsAtBeforeUtc.AddDays(15), m.WindowEndsAtAfterUtc));
        Assert.Empty(saved.Frozen);
        Assert.Equal(up, saved.Current.OffsetDays);

        // Збережені стани відстають від годинника (лютий, а місяці — у початковому стані) — і лишаються як були.
        Assert.Equal(statesBefore, active.Periods.Select(p => p.State));
        await _audit.DidNotReceive().WriteStructureChangeAsync(Arg.Any<StructureChangeRecord>(), Arg.Any<CancellationToken>());
        await _store.Received(1).WriteSettingAsync(
            ProjectWindowSettings.OffsetDaysKey, up.ToString(System.Globalization.CultureInfo.InvariantCulture), Arg.Any<string>(), 9, Now, Arg.Any<CancellationToken>());
        await _audit.Received(1).WriteSecurityEventAsync(
            Arg.Is<SecurityEventRecord>(e => e.EventType == ProjectWindowSettingsHandlers.UpdatedEventType),
            Arg.Any<CancellationToken>());
        _defaults.Received(1).Invalidate();
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Шаблон_ширший_за_нове_вікно_проєкту_блокує_зміну_системного_типового()
    {
        var project = Arrange(10);
        _templates.Add(new ProjectTemplateWindowRow(10, 5, 7, "T_WIDE", 40));
        _templates.Add(new ProjectTemplateWindowRow(10, 6, 8, "T_FITS", 30));
        _templates.Add(new ProjectTemplateWindowRow(999, 9, 7, "T_OTHER", 40)); // проєкт не рухається — не блокує

        var preview = await Handler().PreviewAsync(new ProjectWindowSettingsInput(30), CancellationToken.None);
        var blocking = Assert.Single(preview.Blocking);
        Assert.Equal((10, 5, 7, "T_WIDE", 40), (blocking.ProjectId, blocking.ProjectTemplateId, blocking.TemplateId, blocking.TemplateCode, blocking.WindowOffsetDays));

        var error = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => Handler().SaveAsync(new SaveProjectWindowSettingsRequest(30, null, "Наказ 7"), CancellationToken.None));
        Assert.Equal("ECR-PRD-0409", error.ErrorCode);
        Assert.Equal("err.ECR-PRD-0409.templateWindowWider", error.Details!["messageKey"]);
        Assert.Equal($"{project.Code}: T_WIDE", error.Details["templates"]);
        await _store.DidNotReceive().WriteSettingAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());

        // Ширше чи рівне вікно — шаблон не заважає.
        var wide = await Handler().PreviewAsync(new ProjectWindowSettingsInput(40), CancellationToken.None);
        Assert.Empty(wide.Blocking);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Завершений_рік_фіксується_з_журналом_проєкту_і_причиною_адміністратора()
    {
        // Рік проєкту (2026) завершився: зараз лютий 2027.
        _clock.UtcNow.Returns(new DateTime(2027, 2, 1, 9, 0, 0, DateTimeKind.Utc));
        var ended = Arrange(10);
        _templates.Add(new ProjectTemplateWindowRow(10, 5, 7, "T_WIDE", 40)); // зафіксований не рухається — шаблон не блокує

        var saved = await Handler().SaveAsync(new SaveProjectWindowSettingsRequest(30, null, "  Наказ 7  "), CancellationToken.None);

        var expectedReason = $"{ProjectWindowSettingsHandlers.FreezeReason}. Наказ 7";
        Assert.Equal(10, Assert.Single(saved.Frozen).ProjectId);
        Assert.Empty(saved.Moving);
        Assert.Empty(saved.Blocking);
        Assert.Equal(ProjectWindowSettings.DefaultOffsetDays, ended.WindowOffsetDays);
        _store.Received(1).AddChange(Arg.Is<ProjectWindowChange>(c =>
            c.ProjectId == 10 && c.OldOffsetDays == null && c.NewOffsetDays == ProjectWindowSettings.DefaultOffsetDays && c.Reason == expectedReason));
        await _audit.Received(1).WriteStructureChangeAsync(
            Arg.Is<StructureChangeRecord>(r =>
                r.EntityType == "Project" && r.Operation == "ChangeWindow" && r.EntityId == 10
                && r.TemplateVersionId == 0 && r.ChangeReason == expectedReason && r.ChangedByUserId == 9),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    [Trait("Requirement", "project-window")]
    public async Task Без_причини_системне_типове_не_зберігається(string? reason)
    {
        Arrange(10);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().SaveAsync(new SaveProjectWindowSettingsRequest(60, null, reason!), CancellationToken.None));

        Assert.Equal("err.ECR-REQ-0422.windowReasonRequired", error.Details!["messageKey"]);
        await _store.DidNotReceive().WriteSettingAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Зміна_лише_перемикача_нічого_не_фіксує_і_не_блокує()
    {
        Arrange(10);
        _templates.Add(new ProjectTemplateWindowRow(10, 5, 7, "T_WIDE", 400));

        var saved = await Handler().SaveAsync(new SaveProjectWindowSettingsRequest(ProjectWindowSettings.DefaultOffsetDays, false, "Наказ 8"), CancellationToken.None);

        Assert.Empty(saved.Blocking);
        Assert.False(saved.Current.YearEndAutoReopen);
        await _audit.DidNotReceive().WriteStructureChangeAsync(Arg.Any<StructureChangeRecord>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// ⛔ S-1 (аудит 17.12): глобальне <c>Project.Manage</c> без гранта на проєкт 12 — перегляд, відповідь збереження й 409 не
    /// називають ні ідентифікатора, ні коду проєкту 12: лише рядок-лічильник <c>+1</c>. Блокування лишається: збереження
    /// так само відмовляє. Мутація (локально): без <c>Redact</c> — червоний (у переліку 12 і його код).
    /// </summary>
    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Невидимі_проєкти_у_перегляді_й_409_лише_лічильником()
    {
        var visible = Arrange(10);
        Arrange(12);
        _templates.Add(new ProjectTemplateWindowRow(12, 5, 7, "T_WIDE", 40));

        var preview = await Handler().PreviewAsync(new ProjectWindowSettingsInput(30), CancellationToken.None);

        Assert.Equal([10, 0], preview.Moving.Select(m => m.ProjectId));
        Assert.Equal([visible.Code, "+1"], preview.Moving.Select(m => m.Code));
        var blocking = Assert.Single(preview.Blocking);
        Assert.Equal((0, "+1", 0, 0), (blocking.ProjectId, blocking.ProjectCode, blocking.ProjectTemplateId, blocking.TemplateId));

        var error = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => Handler().SaveAsync(new SaveProjectWindowSettingsRequest(30, null, "Наказ 9"), CancellationToken.None));
        Assert.Equal("err.ECR-PRD-0409.templateWindowWider", error.Details!["messageKey"]);
        Assert.Equal("+1: +1", error.Details["templates"]); // проєкт 10 не блокує — коду PLANT_A немає
        var wider = Assert.IsAssignableFrom<IEnumerable<ProjectWindowSettingsBlockingTemplate>>(error.Details["widerTemplates"]);
        Assert.DoesNotContain(wider, w => w.ProjectId == 12);
        await _store.DidNotReceive().WriteSettingAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());

        // Без шаблону-блокувальника збереження проходить, а відповідь так само без проєкту 12.
        _templates.Clear();
        var saved = await Handler().SaveAsync(new SaveProjectWindowSettingsRequest(30, null, "Наказ 9"), CancellationToken.None);
        Assert.Equal([10, 0], saved.Moving.Select(m => m.ProjectId));
        Assert.Equal([visible.Code, "+1"], saved.Moving.Select(m => m.Code));
    }
}
