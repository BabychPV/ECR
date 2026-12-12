using Ecr.Api.Controllers;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// L1-19 (AN-31 хвіст): автор повторює СВОЮ провалену задачу лише доти, доки право на
/// САМУ дію (за типом задачі і її документом) ще за ним. Збір, синк подій і перевірка
/// узгодженості прав під час виконання не перевіряють — відкликання права мало б
/// лишати «Повторити» в шухляді «Мої задачі» живою кнопкою.
/// </summary>
/// <remarks>
/// Відмова — та сама <c>403 jobNotYours</c>, що й для чужої задачі: автор і так знає, що
/// задача його, а перелік прав чи документів тут не розкривається. Експорт та імпорт
/// права перевіряють самі під час виконання — для них нічого не змінилося.
/// </remarks>
public sealed class JobRestartTargetRightTests
{
    private const int Author = 9;
    private const int Stranger = 10;
    private const long DocumentId = 77;

    private readonly IBackgroundJobScheduler _jobs = Substitute.For<IBackgroundJobScheduler>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData("ICollectionJob")]
    [InlineData("ISourceEventSyncJob")]
    public async Task Збір_і_синк_після_відкликання_Integration_Manage_403(string code)
    {
        var jobId = Failed(code);
        SignedIn("Integration.View");

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Controller().Restart(jobId, CancellationToken.None));

        Assert.Equal("err.ECR-AUTH-0403.jobNotYours", denied.Details?["messageKey"]);
        await _jobs.DidNotReceive().RestartAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData("ICollectionJob")]
    [InlineData("ISourceEventSyncJob")]
    public async Task Збір_і_синк_з_правом_Integration_Manage_повторюються(string code)
    {
        var jobId = Failed(code);
        SignedIn("Integration.Manage");

        Assert.IsType<AcceptedResult>(await Controller().Restart(jobId, CancellationToken.None));
        await _jobs.Received(1).RestartAsync(jobId, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Перевірка_узгодженості_без_System_RunJob_403_а_з_правом_повторюється()
    {
        var jobId = Failed("IConsistencyCheckJob");
        SignedIn("Integration.View");

        await Assert.ThrowsAsync<AccessDeniedException>(() => Controller().Restart(jobId, CancellationToken.None));
        await _jobs.DidNotReceive().RestartAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());

        SignedIn("System.RunJob");
        Assert.IsType<AcceptedResult>(await Controller().Restart(jobId, CancellationToken.None));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Перерахунок_документа_що_став_невидимим_авторові_403_jobNotYours()
    {
        var jobId = Failed("IRecalculationJob", DocumentId);
        SignedIn("Document.View");
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(EditDecision.Deny(EditDenyReason.NoGrant));

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Controller().Restart(jobId, CancellationToken.None));

        // Відповідь — та сама, що для чужої задачі: без 404 документа і без назви права.
        Assert.Equal("ECR-AUTH-0403", denied.ErrorCode);
        Assert.Equal("err.ECR-AUTH-0403.jobNotYours", denied.Details?["messageKey"]);
        await _jobs.DidNotReceive().RestartAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Перерахунок_документа_автор_без_Document_View_403()
    {
        var jobId = Failed("IRecalculationJob", DocumentId);
        SignedIn();
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(EditDecision.Allow());

        await Assert.ThrowsAsync<AccessDeniedException>(() => Controller().Restart(jobId, CancellationToken.None));
        await _jobs.DidNotReceive().RestartAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Перерахунок_документа_з_правом_і_видимістю_повторюється()
    {
        var jobId = Failed("IRecalculationJob", DocumentId);
        SignedIn("Document.View");
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(EditDecision.Allow());

        Assert.IsType<AcceptedResult>(await Controller().Restart(jobId, CancellationToken.None));
        await _jobs.Received(1).RestartAsync(jobId, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Невідомий_тип_задачі_автору_без_ViewHealth_закритий()
    {
        var jobId = Failed("IUnknownJob");
        SignedIn();

        await Assert.ThrowsAsync<AccessDeniedException>(() => Controller().Restart(jobId, CancellationToken.None));
        await _jobs.DidNotReceive().RestartAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// R9-F3 / F3-02 + S-2: право на чужу задачу (<c>System.RunJob</c>) не замінює небезпечного права на саму
    /// дію: чужий збір чи синк — лише з <c>Integration.Manage</c>. (Перевірка узгодженості тут не перелічена:
    /// <c>System.RunJob</c> і є її правом на дію.)
    /// </summary>
    /// <remarks>Мутація: прибрати перевірку <c>DangerousActionPermission</c> після дозволу — червоніє.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData("ICollectionJob", "Integration.Manage")]
    [InlineData("ISourceEventSyncJob", "Integration.Manage")]
    public async Task З_RunJob_чужий_збір_і_синк_без_Integration_Manage_не_повторити(string code, string required)
    {
        var jobId = Failed(code);
        _jobs.GetCreatedByUserIdAsync(jobId, Arg.Any<CancellationToken>()).Returns(Stranger);
        SignedIn("System.RunJob");

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Controller().Restart(jobId, CancellationToken.None));

        Assert.Equal("err.ECR-AUTH-0403.permission", denied.Details?["messageKey"]);
        Assert.Equal(required, denied.Details?["permission"]);
        await _jobs.DidNotReceive().RestartAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _audit.DidNotReceive().WriteSecurityEventAsync(Arg.Any<SecurityEventRecord>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// R9-F3 / F3-02: з правом на дію чужий збір повторюється — і повтор лягає в журнал безпеки
    /// (хто повторив, чию задачу).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task З_RunJob_і_Integration_Manage_чужий_збір_повторюється_і_лишає_слід()
    {
        var jobId = Failed("ICollectionJob");
        _jobs.GetCreatedByUserIdAsync(jobId, Arg.Any<CancellationToken>()).Returns(Stranger);
        SignedIn("System.RunJob", "Integration.Manage");

        Assert.IsType<AcceptedResult>(await Controller().Restart(jobId, CancellationToken.None));

        await _audit.Received(1).WriteSecurityEventAsync(
            Arg.Is<SecurityEventRecord>(e =>
                e.EventType == RestartJobHandler.RestartedEventType
                && e.ChangedByUserId == Author
                && e.TargetUserId == Stranger
                && e.DetailsJson != null && e.DetailsJson.Contains(jobId, StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData("IExcelExportJob")]
    [InlineData("IExcelImportJob")]
    public async Task Експорт_та_імпорт_самі_перевіряють_право_тому_перезапуск_автору_лишається(string code)
    {
        var jobId = Failed(code, DocumentId);
        SignedIn();

        Assert.IsType<AcceptedResult>(await Controller().Restart(jobId, CancellationToken.None));
    }

    // Реальний формат Quartz для цільових задач: `{Тип}~{ціль}~{guid}` (TargetPrefixOf).
    private const string Guid32 = "0123456789abcdef0123456789abcdef";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Quartz_перерахунок_документа_видимий_повторюється_а_невидимий_403()
    {
        var jobId = Failed("IRecalculationJob", DocumentId, $"IRecalculationJob~doc{DocumentId}-p202609~{Guid32}");
        SignedIn("Document.View");
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(EditDecision.Allow());

        Assert.IsType<AcceptedResult>(await Controller().Restart(jobId, CancellationToken.None));

        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(EditDecision.Deny(EditDenyReason.NoGrant));

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Controller().Restart(jobId, CancellationToken.None));
        Assert.Equal("err.ECR-AUTH-0403.jobNotYours", denied.Details?["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Quartz_каскад_правки_документа_видимий_повторюється()
    {
        var jobId = Failed("IFormulaRecalculationJob", DocumentId, $"IFormulaRecalculationJob~d{DocumentId}~{Guid32}");
        SignedIn("Document.View");
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(EditDecision.Allow());

        Assert.IsType<AcceptedResult>(await Controller().Restart(jobId, CancellationToken.None));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Quartz_синк_подій_джерела_потребує_Integration_Manage()
    {
        var jobId = Failed("ISourceEventSyncJob", null, $"ISourceEventSyncJob~src1~{Guid32}");
        SignedIn("Integration.View");

        await Assert.ThrowsAsync<AccessDeniedException>(() => Controller().Restart(jobId, CancellationToken.None));

        SignedIn("Integration.Manage");
        Assert.IsType<AcceptedResult>(await Controller().Restart(jobId, CancellationToken.None));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Quartz_скан_сиріт_лише_з_ViewHealth()
    {
        var jobId = Failed("IOrphanScanJob", null, $"IOrphanScanJob~all~{Guid32}");
        SignedIn("Period.Reopen");

        await Assert.ThrowsAsync<AccessDeniedException>(() => Controller().Restart(jobId, CancellationToken.None));

        SignedIn("System.ViewHealth");
        Assert.IsType<AcceptedResult>(await Controller().Restart(jobId, CancellationToken.None));
    }

    /// <summary>
    /// ✎ Аудит BL-4: провалений перерахунок «з затвердженими» (B80 N5: <c>includeApproved: true</c> у payload) повторює
    /// від імені першого автора те, що переписує ЗАТВЕРДЖЕНІ аркуші, — без <c>Calculation.RecalculateApprovedDependents</c>
    /// у того, хто повторює, — 403; той самий перерахунок без перекриття — повторюється.
    /// </summary>
    /// <remarks>Без виправлення червоний: повтор проходив з одним лише <c>System.RunJob</c>.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "BL-4")]
    [InlineData("IRecalculationJob", """{"DocumentId":77,"PeriodKey":202609,"RecalculateSubmitted":true,"IncludeApproved":true,"OverrideUserId":5}""")]
    [InlineData("IRegistryImpactRecalculationJob", """{"documentId":77,"periodKey":202609,"includeApproved":true}""")]
    public async Task BL_4_повтор_перерахунку_з_затвердженими_потребує_права_на_перекриття(string code, string payload)
    {
        var jobId = Failed(code, DocumentId, payload: payload);
        _jobs.GetCreatedByUserIdAsync(jobId, Arg.Any<CancellationToken>()).Returns((int?)null);
        SignedIn("System.RunJob");

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Controller().Restart(jobId, CancellationToken.None));

        Assert.Equal("err.ECR-AUTH-0403.permission", denied.Details?["messageKey"]);
        Assert.Equal("Calculation.RecalculateApprovedDependents", denied.Details?["permission"]);
        await _jobs.DidNotReceive().RestartAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());

        SignedIn("System.RunJob", "Calculation.RecalculateApprovedDependents");
        Assert.IsType<AcceptedResult>(await Controller().Restart(jobId, CancellationToken.None));
    }

    /// <summary>✎ Аудит BL-4: ціль «…-dependents-approved» і невідомий payload перерахунку — так само закрито.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "BL-4")]
    [InlineData("IRecalculationJob~doc77-p202609-dependents-approved~" + Guid32, "{}")]
    [InlineData("IRecalculationJob-" + Guid32, null)]
    [InlineData("IRecalculationJob-" + Guid32, "not json")]
    public async Task BL_4_ціль_з_затвердженими_чи_невідомий_payload_перерахунку_закриті(string jobId, string? payload)
    {
        Failed("IRecalculationJob", DocumentId, jobId, payload ?? "");
        _jobs.GetCreatedByUserIdAsync(jobId, Arg.Any<CancellationToken>()).Returns((int?)null);
        SignedIn("System.RunJob");

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Controller().Restart(jobId, CancellationToken.None));
        Assert.Equal("Calculation.RecalculateApprovedDependents", denied.Details?["permission"]);
    }

    /// <summary>✎ Аудит BL-4: звичайний перерахунок (без перекриття) чужий повторюється з <c>System.RunJob</c>, як і доти.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "BL-4")]
    public async Task BL_4_звичайний_перерахунок_повторюється_без_права_на_перекриття()
    {
        var jobId = Failed("IRecalculationJob", DocumentId, payload: """{"documentId":77,"periodKey":202609,"includeApproved":false}""");
        _jobs.GetCreatedByUserIdAsync(jobId, Arg.Any<CancellationToken>()).Returns((int?)null);
        SignedIn("System.RunJob");

        Assert.IsType<AcceptedResult>(await Controller().Restart(jobId, CancellationToken.None));
    }

    private string Failed(string code, long? documentId = null, string? fullId = null, string payload = """{"documentId":77}""")
    {
        var jobId = fullId ?? $"{code}-{Guid32}";
        _jobs.GetStatusAsync(jobId, Arg.Any<CancellationToken>())
            .Returns(new JobStatus(jobId, "Failed", 30, null, "boom", ErrorCode: "ECR-SYS-0500", DocumentId: documentId));
        _jobs.RestartAsync(jobId, Arg.Any<CancellationToken>()).Returns(true);
        // ✎ BL-4: payload задачі — те, що повтор виконає; без перекриття затверджених.
        _jobs.GetPayloadJsonAsync(jobId, Arg.Any<CancellationToken>()).Returns(payload);
        _jobs.GetCreatedByUserIdAsync(jobId, Arg.Any<CancellationToken>()).Returns(Author);

        return jobId;
    }

    private void SignedIn(params string[] permissions)
    {
        var builder = new AccessBuilder { UserId = Author };
        foreach (var permission in permissions)
        {
            builder.Permission(permission);
        }

        _user.UserId.Returns(Author);
        _access.BuildProfileAsync(Author, Arg.Any<CancellationToken>()).Returns(builder.Build());
    }

    private JobsController Controller() => new(
        new GetJobStatusHandler(_jobs, _access, _user, new FakeUiStringCatalog()),
        new ListJobsHandler(_jobs, _access, _user, new FakeUiStringCatalog()),
        new RestartJobHandler(_jobs, _access, _user, _audit, Substitute.For<Ecr.Domain.Abstractions.IClock>()),
        new CancelJobHandler(_jobs, _access, _user, _audit, Substitute.For<Ecr.Domain.Abstractions.IClock>()));
}
