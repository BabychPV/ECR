using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Integration;

/// <summary>
/// Q-156: автор власної задачі читає її стан без <c>System.ViewHealth</c>;
/// те право лишається обов'язковим лише для ЧУЖИХ задач.
/// </summary>
public sealed class GetJobStatusHandlerTests
{
    private const string JobId = "job-1";
    private const int Author = 9;
    private const int Stranger = 10;

    private readonly IBackgroundJobScheduler _jobs = Substitute.For<IBackgroundJobScheduler>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();

    // ⚠ Q-326: підробка каталогу, не substitute без налаштувань — тести
    // цього файлу навмисно перевіряють ПРАВА, а `status.Message` тут завжди
    // "export-abc": не JSON-конверт, тож резолвер (`JobProgressMessageResolver`)
    // повертає його як є й НІКОЛИ не звертається до каталогу. Підробка лишає
    // це видимим, а не прихованим за незвʼязаним substitute.
    private readonly FakeUiStringCatalog _catalog = new();

    public GetJobStatusHandlerTests()
    {
        _jobs.GetStatusAsync(JobId, Arg.Any<CancellationToken>())
            .Returns(new JobStatus(JobId, "Succeeded", 100, "export-abc", null));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Автор_читає_стан_власної_задачі_без_ViewHealth()
    {
        _user.UserId.Returns(Author);
        _access.BuildProfileAsync(Author, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = Author }.Build());
        _jobs.GetCreatedByUserIdAsync(JobId, Arg.Any<CancellationToken>()).Returns(Author);

        var status = await Handler().HandleAsync(JobId, CancellationToken.None);

        Assert.NotNull(status);
        Assert.Equal("Succeeded", status!.State);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Чужий_без_ViewHealth_відхиляється()
    {
        _user.UserId.Returns(Stranger);
        _access.BuildProfileAsync(Stranger, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = Stranger }.Build());
        _jobs.GetCreatedByUserIdAsync(JobId, Arg.Any<CancellationToken>()).Returns(Author);

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Handler().HandleAsync(JobId, CancellationToken.None));

        Assert.Equal("ECR-AUTH-0403", denied.ErrorCode);
        Assert.Equal("err.ECR-AUTH-0403.jobNotYours", denied.Details!["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task З_ViewHealth_чужа_задача_видима()
    {
        _user.UserId.Returns(Stranger);
        _access.BuildProfileAsync(Stranger, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = Stranger }.Permission(GetJobStatusHandler.Permission).Build());
        _jobs.GetCreatedByUserIdAsync(JobId, Arg.Any<CancellationToken>()).Returns(Author);

        var status = await Handler().HandleAsync(JobId, CancellationToken.None);

        Assert.NotNull(status);
    }

    /// <summary>
    /// AN-108 / P2-03: автора несе вже прочитаний стан — другого читання того самого рядка на кожне опитування немає,
    /// а відповідь і далі несе <c>CreatedByUserId</c>.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Автор_зі_стану_без_другого_читання_журналу(bool viewHealth)
    {
        _user.UserId.Returns(Author);
        var access = new AccessBuilder { UserId = Author };
        _access.BuildProfileAsync(Author, Arg.Any<CancellationToken>())
            .Returns(viewHealth ? access.Permission(GetJobStatusHandler.Permission).Build() : access.Build());
        _jobs.GetStatusAsync(JobId, Arg.Any<CancellationToken>())
            .Returns(new JobStatus(JobId, "Running", 40, null, null, CreatedByUserId: Author));

        var status = await Handler().HandleAsync(JobId, CancellationToken.None);

        Assert.NotNull(status);
        Assert.Equal(Author, status!.CreatedByUserId);
        await _jobs.DidNotReceive().GetCreatedByUserIdAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Чужий_за_автором_зі_стану_відхиляється()
    {
        _user.UserId.Returns(Stranger);
        _access.BuildProfileAsync(Stranger, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = Stranger }.Build());
        _jobs.GetStatusAsync(JobId, Arg.Any<CancellationToken>())
            .Returns(new JobStatus(JobId, "Running", 40, null, null, CreatedByUserId: Author));

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Handler().HandleAsync(JobId, CancellationToken.None));

        Assert.Equal("ECR-AUTH-0403", denied.ErrorCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Анонім_без_ідентифікатора_користувача_відхиляється_до_будь_якого_запиту_до_задач()
    {
        _user.UserId.Returns((int?)null);

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Handler().HandleAsync(JobId, CancellationToken.None));

        Assert.Equal("ECR-AUTH-0401", denied.ErrorCode);
        Assert.Equal("err.ECR-AUTH-0401.anonymous", denied.Details!["messageKey"]);

        // ⛔ Автентифікація перевіряється ДО звернення до планувальника —
        // анонім не має отримувати жодної відомості про існування задачі.
        await _jobs.DidNotReceive().GetStatusAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Невідома_задача_дає_404_а_не_403_без_права()
    {
        _user.UserId.Returns(Stranger);
        _access.BuildProfileAsync(Stranger, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = Stranger }.Build());
        _jobs.GetStatusAsync("unknown", Arg.Any<CancellationToken>())
            .Returns(new JobStatus("unknown", "Unknown", 0, null, null));

        var status = await Handler().HandleAsync("unknown", CancellationToken.None);

        Assert.Null(status);
        await _jobs.DidNotReceive().GetCreatedByUserIdAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Q-326: структурований конверт (<see cref="JobProgressMessageEnvelope"/>)
    /// резолвиться мовою ЧИТАЧА, а не написаний готовим українським рядком —
    /// саме той дефект, який lane6 медіум-аудиту (<c>Q-325</c>) знайшов
    /// системним у 13 файлах фонових задач.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Структурований_конверт_прогресу_резолвиться_каталогом_мовою_читача()
    {
        const string StructuredJobId = "job-structured";
        _catalog.Add("en", "jobs.recalcFormulasDone", "Template formulas: recalculated cells — {cells}.");

        var envelope = new JobProgressMessageEnvelope(
            "jobs.recalcFormulasDone",
            new Dictionary<string, string> { ["cells"] = "42" });
        _jobs.GetStatusAsync(StructuredJobId, Arg.Any<CancellationToken>())
            .Returns(new JobStatus(
                StructuredJobId, "Succeeded", 100, JobProgressMessageCodec.Encode(envelope), null));

        _user.UserId.Returns(Author);
        _user.Language.Returns("en");
        _access.BuildProfileAsync(Author, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = Author }.Build());
        _jobs.GetCreatedByUserIdAsync(StructuredJobId, Arg.Any<CancellationToken>()).Returns(Author);

        var status = await Handler().HandleAsync(StructuredJobId, CancellationToken.None);

        Assert.Equal("Template formulas: recalculated cells — 42.", status!.Message);
    }

    /// <summary>
    /// fx-live-1214-texts AC-2: помилка проваленої задачі, записана конвертом із ключем каталогу, читається мовою користувача
    /// (раніше — готове українське речення на будь-якому інтерфейсі).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Помилка_задачі_конвертом_резолвиться_мовою_читача()
    {
        const string FailedJobId = "job-failed";
        _catalog.Add("en", "err.ECR-CALC-0422.calcSubjectNoResults", "Calculation {code} for {periodKey}: none of the {sourceRows} rows produced a result.");
        var envelope = new JobProgressMessageEnvelope(
            "err.ECR-CALC-0422.calcSubjectNoResults",
            new Dictionary<string, string> { ["code"] = "FLERT", ["periodKey"] = "202612", ["sourceRows"] = "360" });
        _jobs.GetStatusAsync(FailedJobId, Arg.Any<CancellationToken>())
            .Returns(new JobStatus(FailedJobId, "Failed", 0, null, JobProgressMessageCodec.Encode(envelope), ErrorCode: "ECR-CALC-0422"));
        _user.UserId.Returns(Author);
        _user.Language.Returns("en");
        _access.BuildProfileAsync(Author, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = Author }.Build());
        _jobs.GetCreatedByUserIdAsync(FailedJobId, Arg.Any<CancellationToken>()).Returns(Author);

        var status = await Handler().HandleAsync(FailedJobId, CancellationToken.None);

        Assert.Equal("Calculation FLERT for 202612: none of the 360 rows produced a result.", status!.Error);
    }

    /// <summary>
    /// Q-326: старий прямий запис (готовий український текст, ДО цієї
    /// картки) не є JSON-конвертом — лишається читабельним як є, а не
    /// перетворюється на ключ каталогу чи порожнечу.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Старий_прямий_текст_без_конверта_лишається_без_змін()
    {
        const string LegacyJobId = "job-legacy";
        _jobs.GetStatusAsync(LegacyJobId, Arg.Any<CancellationToken>())
            .Returns(new JobStatus(LegacyJobId, "Succeeded", 100, "Перерахунок методологій.", null));

        _user.UserId.Returns(Author);
        _user.Language.Returns("en");
        _access.BuildProfileAsync(Author, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = Author }.Build());
        _jobs.GetCreatedByUserIdAsync(LegacyJobId, Arg.Any<CancellationToken>()).Returns(Author);

        var status = await Handler().HandleAsync(LegacyJobId, CancellationToken.None);

        Assert.Equal("Перерахунок методологій.", status!.Message);
    }

    /// <summary>L3: задача формул документа віддає записані періоди; без параметра - null (клієнт: період правки).</summary>
    [Theory]
    [InlineData("202603,202605", new[] { 202603, 202605 })]
    [InlineData(null, null)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Задача_формул_віддає_записані_періоди_а_без_параметра_null(string? periods, int[]? expected)
    {
        const string FormulaJobId = "job-formula";
        var p = new Dictionary<string, string> { [FormulaRecalcOutcome.WrittenParam] = "3" };
        if (periods is not null)
        {
            p[FormulaRecalcOutcome.PeriodsParam] = periods;
        }

        _jobs.GetStatusAsync(FormulaJobId, Arg.Any<CancellationToken>())
            .Returns(new JobStatus(
                FormulaJobId, "Succeeded", 100,
                JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(FormulaRecalcOutcome.DoneKey, p)), null));
        _user.UserId.Returns(Author);
        _user.Language.Returns("en");
        _access.BuildProfileAsync(Author, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = Author }.Build());
        _jobs.GetCreatedByUserIdAsync(FormulaJobId, Arg.Any<CancellationToken>()).Returns(Author);

        var status = await Handler().HandleAsync(FormulaJobId, CancellationToken.None);

        Assert.Equal(3, status!.WrittenCount);
        Assert.Equal(expected, status.WrittenPeriods?.ToArray());
    }

    private GetJobStatusHandler Handler() => new(_jobs, _access, _user, _catalog);
}
