using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Scripting;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations.Scripting;

/// <summary>
/// ✎ AZ-1: перегляд скрипта на документі проганяє текст над даними, які текст сам називає. Право на власний текст —
/// <c>Calculation.EditFormula</c>; кожне джерело (довідник, документ-джерело DOCVALUE, довідковий потік) — за правилом
/// звичайного шляху його читання, ДО першого читання (<see cref="ScriptPreviewRequest.AuthorizeSources"/>).
/// </summary>
/// <remarks>
/// Рушій тут підставний: він кличе перевірку з джерелами, які назвав би справжній (<c>ScriptCalculationModule</c>; те, що
/// справжній кличе її до читань і з правильними джерелами, — <c>ScriptPreviewSourceGateTests</c> у тестах рушія).
/// Мутації: прибрати перевірку тексту чи будь-яку з гілок <c>AuthorizeSourcesAsync</c> — відповідний тест червоний.
/// </remarks>
public sealed class ScriptPreviewSourceAccessTests
{
    private const int MethodologyId = 5;
    private const int VersionId = 50;
    private const long DocumentId = 700;
    private const long SourceDocumentId = 800;
    private const int ProjectId = 3;
    private const int RegistryId = 42;
    private const string Saved = "rows from T1;\noutput OUT_A : t = row.Hours;";
    private const string Edited = "rows from T1;\noutput OUT_A : t = row.Hours * 2;";

    private static readonly DateTime Now = new(2099, 3, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly IMethodologyDraftStore _drafts = Substitute.For<IMethodologyDraftStore>();
    private readonly IMethodologyStore _store;
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly IScriptPreviewRunner _runner = Substitute.For<IScriptPreviewRunner>();
    private ScriptDataSources _sources = new([], [], [], []);

    public ScriptPreviewSourceAccessTests()
    {
        _store = ScriptTestKit.Store(ScriptTestKit.Table(
            "T1", [ScriptTestKit.Column(1, "Hours"), ScriptTestKit.Column(2, "OUT_A", CellDataType.Calculated)]));
        _clock.UtcNow.Returns(Now);
        _user.UserId.Returns(9);
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(EditDecision.Allow());
        _access.DocumentProjectIdAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns((int?)ProjectId);

        var methodology = ScriptTestKit.NewMethodology("ALPHA", MethodologyId);
        var version = ScriptTestKit.NewVersion(methodology, VersionId);
        version.SetScript(Saved, ScriptCompiler.Hash(Saved));
        _drafts.FindVersionAsync(VersionId, Arg.Any<CancellationToken>()).Returns(version);
        _drafts.FindAsync(MethodologyId, Arg.Any<CancellationToken>()).Returns(methodology);

        // Як справжній рушій: спершу рішення про джерела, потім (і лише тоді) прогін.
        _runner.RunAsync(Arg.Any<ScriptPreviewRequest>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var request = call.Arg<ScriptPreviewRequest>();
                Assert.NotNull(request.AuthorizeSources);
                await request.AuthorizeSources!(_sources, CancellationToken.None);
                return new ScriptPreviewResult([]);
            });
    }

    private PreviewMethodologyScriptHandler Handler()
        => new(_drafts, new ScriptAnalyzer(new ScriptSourceCompiler(_drafts, _store), ScriptTestKit.Checker(_store, _drafts), _clock), _access, _user, _runner);

    private void Use(AccessProfile profile) => _access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(profile);

    private static AccessBuilder Viewer()
        => new AccessBuilder { UserId = 9 }
            .Permission(PreviewMethodologyScriptHandler.Permission)
            .Permission(PreviewMethodologyScriptHandler.DocumentPermission);

    private Task<ScriptPreviewDto> PreviewAsync(string? text)
        => Handler().HandleAsync(VersionId, new PreviewMethodologyScriptRequest(text, DocumentId, 209901), CancellationToken.None);

    /// <summary>Профіль з глобальними правами й роллю з областю на проєкт документа.</summary>
    private static AccessProfile Scoped(IEnumerable<string> permissions, ScopedProjectAccess scoped)
        => new()
        {
            CacheKey = "k",
            UserId = 9,
            SecurityStamp = "s",
            Permissions = permissions.ToHashSet(),
            Grants = new Dictionary<string, GrantLevel>(),
            Denies = new HashSet<string>(),
            RoleIds = new HashSet<int>(),
            OwnerScopedProjectIds = new HashSet<int>(),
            Scoped = new Dictionary<int, ScopedProjectAccess> { [ProjectId] = scoped },
        };

    private static async Task<AccessDeniedException> DeniedAsync(Task task)
        => await Assert.ThrowsAsync<AccessDeniedException>(() => task);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Finding", "AZ-1")]
    public async Task Власний_текст_без_EditFormula_403_а_збережений_текст_і_порожній_проганяються()
    {
        Use(Viewer().Build());

        // Читач підставляє свій текст — це вже авторство: 403 з кодом права, рушій не викликано.
        var denied = await DeniedAsync(PreviewAsync(Edited));
        Assert.Equal("err.ECR-AUTH-0403.permission", denied.Details!["messageKey"]);
        Assert.Equal(PreviewMethodologyScriptHandler.TextPermission, denied.Details["permission"]);
        await _runner.DidNotReceiveWithAnyArgs().RunAsync(default!, default);

        // Редактор у режимі читання шле збережений текст (кінці рядків — як завгодно) або нічого — перегляд працює.
        await PreviewAsync(Saved.Replace("\n", "\r\n", StringComparison.Ordinal));
        await PreviewAsync(null);
        await _runner.Received(2).RunAsync(Arg.Any<ScriptPreviewRequest>(), Arg.Any<CancellationToken>());

        // Автор (EditFormula) проганяє і незбережений текст.
        Use(Viewer().Permission(PreviewMethodologyScriptHandler.TextPermission).Build());
        await PreviewAsync(Edited);
        await _runner.Received(3).RunAsync(Arg.Any<ScriptPreviewRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Finding", "AZ-1")]
    public async Task Довідник_під_забороною_спільною_чи_ролі_з_областю_на_проєкт_документа_403()
    {
        _sources = new ScriptDataSources([RegistryId], [], [], []);

        Use(Viewer().Deny(ResourceKind.Registry, RegistryId).Build());
        var denied = await DeniedAsync(PreviewAsync(null));
        Assert.Equal("err.ECR-AUTH-0403.scriptPreviewRegistryDenied", denied.Details!["messageKey"]);

        // Заборона ролі з областю на проєкт документа (P50) — так само.
        Use(Scoped(
            [PreviewMethodologyScriptHandler.Permission, PreviewMethodologyScriptHandler.DocumentPermission],
            new(new Dictionary<string, GrantLevel>(), new HashSet<string>(), new HashSet<int>(), new HashSet<string>())
            {
                RegistryDenies = new HashSet<int> { RegistryId },
            }));
        Assert.Equal(
            "err.ECR-AUTH-0403.scriptPreviewRegistryDenied",
            (await DeniedAsync(PreviewAsync(null))).Details!["messageKey"]);

        // Без заборони — перегляд іде.
        Use(Viewer().Build());
        await PreviewAsync(null);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Finding", "AZ-1")]
    public async Task Довідкові_потоки_лише_з_глобальним_Calculation_View_як_у_читань_потоків()
    {
        _sources = new ScriptDataSources([], [], [], ["S1"]);

        // Calculation.View лише з ролі з областю на проєкт документа: перегляд пускає, але потоки не належать проєкту.
        Use(Scoped(
            [PreviewMethodologyScriptHandler.DocumentPermission],
            new(new Dictionary<string, GrantLevel>(), new HashSet<string>(), new HashSet<int>(),
                new HashSet<string> { PreviewMethodologyScriptHandler.Permission })));
        var denied = await DeniedAsync(PreviewAsync(null));
        Assert.Equal("err.ECR-AUTH-0403.scriptPreviewStreamDenied", denied.Details!["messageKey"]);

        Use(Viewer().Build());
        await PreviewAsync(null);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Finding", "AZ-1")]
    public async Task Документ_джерело_DOCVALUE_невидимий_без_права_чи_невідомий_403()
    {
        Use(Viewer().Build());

        // Читач не назвав документів — відмова, а не пропуск.
        _sources = new ScriptDataSources([], ["HSE400"], null, []);
        Assert.Equal(
            "err.ECR-AUTH-0403.scriptPreviewSourceDocumentDenied",
            (await DeniedAsync(PreviewAsync(null))).Details!["messageKey"]);

        // Документ-джерело невидимий (режим власника: чужий документ) — та сама відмова, без його ідентифікатора.
        _sources = new ScriptDataSources([], ["HSE400"], [SourceDocumentId], []);
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), SourceDocumentId, Arg.Any<CancellationToken>())
            .Returns(EditDecision.Deny(EditDenyReason.NoGrant));
        var invisible = await DeniedAsync(PreviewAsync(null));
        Assert.Equal("err.ECR-AUTH-0403.scriptPreviewSourceDocumentDenied", invisible.Details!["messageKey"]);
        Assert.DoesNotContain(invisible.Details.Values, v => v is string text && text.Contains("800", StringComparison.Ordinal));

        // Видимий — перегляд іде.
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), SourceDocumentId, Arg.Any<CancellationToken>())
            .Returns(EditDecision.Allow());
        await PreviewAsync(null);

        // Документ без шаблонів-джерел нічого не вимагає.
        _sources = new ScriptDataSources([], [], null, []);
        await PreviewAsync(null);
    }
}
