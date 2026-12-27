using System.Reflection;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// <c>GET</c>/<c>PATCH …/documents/{id}/header</c> — читання й запис значень
/// шапки документа. Право на <c>PATCH</c> — грант <c>Write</c> на проєкт
/// (той самий рівень грануляції, що <see cref="ChangeDocumentKeyHandler"/>),
/// БЕЗ окремого функціонального права — той самий підхід, що
/// <c>PatchCellsHandler</c>. Стан, аудит, перерахунок і версія — <c>C2</c>
/// enterprise-аудиту; наскрізно їх же перевіряє <c>DocumentHeaderPatchTests</c>
/// (`Ecr.Api.Tests`, справжній HTTP і SQL Server).
/// </summary>
public sealed class DocumentHeaderHandlersTests
{
    private const long DocumentId = 501;
    private const int ProjectId = 10;
    private const int TemplateVersionId = 1;
    private const int SheetDefId = 20;

    private static readonly DateTime Now = new(2026, 2, 10, 9, 0, 0, DateTimeKind.Utc);

    private readonly IDocumentStore _documents = Substitute.For<IDocumentStore>();
    private readonly IMetadataCache _metadataCache = Substitute.For<IMetadataCache>();
    private readonly IDocumentHeaderStore _headers = Substitute.For<IDocumentHeaderStore>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IPeriodStore _periods = Substitute.For<IPeriodStore>();
    private readonly IDocumentKeyStore _documentLock = Substitute.For<IDocumentKeyStore>();
    private readonly IDocumentDeletionStore _workflowFacts = Substitute.For<IDocumentDeletionStore>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly IBackgroundJobScheduler _jobs = Substitute.For<IBackgroundJobScheduler>();
    private readonly IClock _clock = Substitute.For<IClock>();

    private readonly Project _project = NewProject();

    /// <summary>Чи виконується зараз тіло <see cref="IUnitOfWork.ExecuteInTransactionAsync"/>.</summary>
    private bool _inTransaction;

    private readonly HeaderFieldDef _area = new(
        TemplateVersionId, EcrCode.Create("Area"),
        new LocalizedText(new Dictionary<string, string> { ["en"] = "Area" }), 0, CellDataType.String);

    private readonly HeaderFieldDef _count = new(
        TemplateVersionId, EcrCode.Create("Count"),
        new LocalizedText(new Dictionary<string, string> { ["en"] = "Count" }), 1, CellDataType.Int);

    private const int PermitRegistryDefId = 7;

    private readonly HeaderFieldDef _permit = new(
        TemplateVersionId, EcrCode.Create("Permit"),
        new LocalizedText(new Dictionary<string, string> { ["en"] = "Permit" }), 2, CellDataType.Lookup);

    public DocumentHeaderHandlersTests()
    {
        _permit.SetLookup(PermitRegistryDefId);

        // ⚠ Ідентифікатори, як їх дала б база: запис і журнал ключують поле за Id.
        var id = typeof(Entity<int>).GetProperty("Id")!;
        id.SetValue(_area, 1);
        id.SetValue(_count, 2);
        id.SetValue(_permit, 3);

        _user.UserId.Returns(9);
        _user.CorrelationId.Returns("corr-1");
        _clock.UtcNow.Returns(Now);

        _documents.FindAsync(DocumentId, Arg.Any<PeriodKeyFilter>(), Arg.Any<CancellationToken>())
            .Returns(new DocumentSummary(
                DocumentId, ProjectId, "FILE-1", DateTime.UtcNow, SheetCount: 1,
                new Dictionary<string, string>(StringComparer.Ordinal)));
        _documents.GetTemplateVersionIdAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(TemplateVersionId);

        _metadataCache.GetAsync(TemplateVersionId, Arg.Any<CancellationToken>()).Returns(new TemplateVersionSnapshot(
            TemplateVersionId, 0, [], new Dictionary<int, ColumnDef>(), new Dictionary<(int, string), RowDef>())
        {
            HeaderFields = [_area, _count, _permit],
        });

        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }
                .Permission("Document.View").Permission("Registry.View")
                .Grant(ResourceKind.Project, ProjectId, GrantLevel.Write)
                .Build());
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(EditDecision.Allow());

        _headers.GetValuesAsync(DocumentId, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, DocumentHeaderValueData>());

        _periods.FindProjectAsync(ProjectId, Arg.Any<CancellationToken>()).Returns(_project);
        _workflowFacts.LockWorkflowFactsAsync(DocumentId, Arg.Any<CancellationToken>())
            .Returns(new DocumentWorkflowFacts([], HasWorkflowHistory: false));

        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                _inTransaction = true;
                try
                {
                    await call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1));
                }
                finally
                {
                    _inTransaction = false;
                }
            });
    }

    private GetDocumentHeaderHandler Get() => new(_documents, _metadataCache, _headers, _access, _user);

    private PatchDocumentHeaderHandler Patch() => PatchWith(Substitute.For<IRegistryStore>());

    private readonly FakePermitGroupResolver _groups = new();

    private PatchDocumentHeaderHandler PatchWith(IRegistryStore registries) => new(
        _documents, _metadataCache, _headers, _access, _user,
        _periods, _documentLock, _workflowFacts, _uow, _audit, _jobs, _clock, Substitute.For<ISheetEditGate>(),
        registries, _groups);

    /// <summary>Версія, яку клієнт отримав би з <c>GET</c> на цьому стані шапки.</summary>
    private async Task<string> VersionOfAsync(Dictionary<int, DocumentHeaderValueData> values)
    {
        _headers.GetValuesAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(values);
        return (await Get().HandleAsync(DocumentId, CancellationToken.None)).Version;
    }

    /// <summary>Стан шапки до правки (читання в транзакції) і після неї (відповідь).</summary>
    private void Values(Dictionary<int, DocumentHeaderValueData> before, Dictionary<int, DocumentHeaderValueData> after)
        => _headers.GetValuesAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(before, after);

    private static PatchDocumentHeaderRequest Request(string version, params PatchHeaderField[] fields)
        => new(fields, version);

    private static Project NewProject()
    {
        var project = new Project(
            EcrCode.Create("PRJ"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Project" }),
            new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31),
            TemplateVersionId, PeriodKind.Monthly, 1, "Asia/Atyrau");
        typeof(Entity<int>).GetProperty("Id")!.SetValue(project, ProjectId);
        return project;
    }

    /// <summary>Додає проєкту період у заданому стані (EF робить це навігацією).</summary>
    private void AddPeriod(int periodKey, PeriodState state)
    {
        var key = new PeriodKey(periodKey);
        var period = new Period(
            ProjectId, key, (byte)key.Sequence,
            new DateOnly(key.Year, key.Sequence, 1),
            new DateOnly(key.Year, key.Sequence, DateTime.DaysInMonth(key.Year, key.Sequence)));
        period.AdvanceTo(state, Now);

        var periods = (List<Period>)typeof(Project)
            .GetField("_periods", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(_project)!;
        periods.Add(period);
    }

    private void SheetIs(DocumentStatus status)
    {
        var state = new ApprovalState(DocumentId, SheetDefId, 202601);
        state.Submit(1, Now);
        if (status == DocumentStatus.Approved)
        {
            state.Approve(1, Now);
        }

        _workflowFacts.LockWorkflowFactsAsync(DocumentId, Arg.Any<CancellationToken>())
            .Returns(new DocumentWorkflowFacts([state], HasWorkflowHistory: true));
    }

    private async Task AssertNothingWrittenAsync()
    {
        await _headers.DidNotReceive().SaveValuesAsync(
            Arg.Any<long>(), Arg.Any<IReadOnlyDictionary<int, DocumentHeaderValueData>>(), Arg.Any<CancellationToken>());
        await _audit.DidNotReceive().WriteSecurityEventAsync(Arg.Any<SecurityEventRecord>(), Arg.Any<CancellationToken>());
        await _jobs.DidNotReceive().EnqueueExclusiveAsync<IRecalculationJob>(
            Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task GET_повертає_усі_поля_версії_навіть_без_значення()
    {
        var result = await Get().HandleAsync(DocumentId, CancellationToken.None);

        Assert.Equal(3, result.Fields.Count);
        var field = Assert.Single(result.Fields, f => f.Code == "Area");
        Assert.Null(field.Value);
        Assert.False(field.IsRequired);
        Assert.Null(field.LookupRegistryDefId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task GET_Lookup_поле_несе_LookupRegistryDefId()
    {
        var result = await Get().HandleAsync(DocumentId, CancellationToken.None);

        var permit = Assert.Single(result.Fields, f => f.Code == "Permit");
        Assert.Equal(PermitRegistryDefId, permit.LookupRegistryDefId);

        var nonLookup = Assert.Single(result.Fields, f => f.Code == "Area");
        Assert.Null(nonLookup.LookupRegistryDefId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task GET_повертає_записане_значення()
    {
        _headers.GetValuesAsync(DocumentId, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, DocumentHeaderValueData>
            {
                [_area.Id] = new() { ValueString = "Nordfield" },
            });

        var result = await Get().HandleAsync(DocumentId, CancellationToken.None);

        Assert.Equal("Nordfield", Assert.Single(result.Fields, f => f.Code == "Area").Value);
    }

    /// <summary>
    /// Версія залежить від ЗНАЧЕННЯ, а не від форми його запису: число з
    /// шістнадцятьма нулями з бази — та сама версія, що й без них.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task GET_версія_змінюється_зі_значенням_і_не_залежить_від_масштабу_числа()
    {
        var empty = await VersionOfAsync([]);
        var a = await VersionOfAsync(new() { [_count.Id] = new() { ValueNumeric = 12.5m } });
        var scaled = await VersionOfAsync(new() { [_count.Id] = new() { ValueNumeric = 12.5000000000000000m } });
        var b = await VersionOfAsync(new() { [_count.Id] = new() { ValueNumeric = 13m } });
        var cleared = await VersionOfAsync(new() { [_count.Id] = DocumentHeaderValueData.Empty });

        Assert.Equal(a, scaled);
        Assert.Equal(4, new[] { empty, a, b, cleared }.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task GET_без_доступу_до_документа_відхиляється()
    {
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(EditDecision.Deny(EditDenyReason.NoGrant));

        // ⛔ B-08: невидимий документ — 404, як і відсутній, а не 403.
        var notFound = await Assert.ThrowsAsync<NotFoundException>(() => Get().HandleAsync(DocumentId, CancellationToken.None));
        Assert.Equal("ECR-DOC-0404", notFound.ErrorCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task PATCH_записує_значення_і_повертає_оновлений_стан()
    {
        var version = await VersionOfAsync([]);
        Values([], new() { [_area.Id] = new() { ValueString = "Nordfield" } });

        var result = await Patch().HandleAsync(
            DocumentId, Request(version, new PatchHeaderField("Area", "Nordfield", false)), CancellationToken.None);

        await _headers.Received(1).SaveValuesAsync(
            DocumentId,
            Arg.Is<IReadOnlyDictionary<int, DocumentHeaderValueData>>(
                d => d.Count == 1 && d[_area.Id].ValueString == "Nordfield"),
            Arg.Any<CancellationToken>());

        Assert.Equal("Nordfield", Assert.Single(result.Fields, f => f.Code == "Area").Value);
        Assert.Equal(PermitRegistryDefId, Assert.Single(result.Fields, f => f.Code == "Permit").LookupRegistryDefId);
        Assert.NotEqual(version, result.Version);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task PATCH_невідомий_код_поля_дає_ECR_HDR_0404()
    {
        var error = await Assert.ThrowsAsync<NotFoundException>(() => Patch().HandleAsync(
            DocumentId, Request("v", new PatchHeaderField("NoSuchField", "x", false)), CancellationToken.None));

        Assert.Equal("ECR-HDR-0404", error.ErrorCode);
        Assert.Equal("err.ECR-HDR-0404.headerField", error.Details!["messageKey"]);

        await AssertNothingWrittenAsync();
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task PATCH_типова_невідповідність_дає_ECR_HDR_0422()
    {
        // Count — Int; нечисловий рядок не парситься як число взагалі
        // (на відміну від String-поля, яке через HeaderValueReader.Text
        // приймає будь-яке значення через ToString — тому мішень тут саме
        // числове поле, а не Area).
        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => Patch().HandleAsync(
            DocumentId, Request("v", new PatchHeaderField("Count", "not-a-number", false)), CancellationToken.None));

        Assert.Equal("ECR-HDR-0422", error.ErrorCode);
    }

    /// <summary>
    /// N1-07/N1-08: запис, якого немає в довіднику ПОЛЯ, — це завжди `ECR-HDR-0422` із ключем
    /// `lookupEntryMissing`: і неіснуючий Id, і запис ЧУЖОГО довідника (інакше різниця 422/4223 розкрила б, чи
    /// існує запис у довіднику, якого читач може не бачити). Мутація (CI): повернути `FindExistingEntryIdsAsync`
    /// чи ключ `validationBlocked` → червоніє.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [InlineData("none")]
    [InlineData("foreign")]
    public async Task PATCH_запис_якого_немає_в_довіднику_поля_дає_однакову_відповідь_lookupEntryMissing(string kind)
    {
        const long entryId = 777;
        var registries = Substitute.For<IRegistryStore>();
        IReadOnlyList<RegistryEntryStanding> standings = kind == "none"
            ? []
            : [new RegistryEntryStanding(entryId, PermitRegistryDefId + 1, true, false, null, null)];
        registries.FindEntryStandingsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(standings);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => PatchWith(registries).HandleAsync(
            DocumentId, Request("v", new PatchHeaderField("Permit", entryId.ToString(System.Globalization.CultureInfo.InvariantCulture), false)),
            CancellationToken.None));

        Assert.Equal("ECR-HDR-0422", error.ErrorCode);
        Assert.Equal("err.ECR-HDR-0422.lookupEntryMissing", error.Details!["messageKey"]);
        Assert.Equal("Permit", error.Details["headerFieldCode"]);

        await AssertNothingWrittenAsync();
    }

    private IRegistryStore EntryOf(long entryId, int registryDefId)
    {
        var registries = Substitute.For<IRegistryStore>();
        registries.FindEntryStandingsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new List<RegistryEntryStanding> { new(entryId, registryDefId, true, false, null, null) });
        return registries;
    }

    // ── PRMG: ціль поля шапки — ГРУПА типів дозволів (PermitRegistryDefId = id прихованого реєстру групи).
    // Мутація: прибрати LookupTargetMatcher.Belongs із D-12/N1-08 (повернути пряме порівняння) — перший тест червоніє.

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task PATCH_група_запис_реєстру_члена_приймається()
    {
        const long entryId = 777;
        const int memberRegistry = PermitRegistryDefId + 1;
        _groups.WithGroup(PermitRegistryDefId, [memberRegistry]);
        var version = await VersionOfAsync([]);
        Values([], new() { [_permit.Id] = new() { ValueRegistryEntryId = entryId } });

        await PatchWith(EntryOf(entryId, memberRegistry)).HandleAsync(
            DocumentId,
            Request(version, new PatchHeaderField("Permit", entryId.ToString(System.Globalization.CultureInfo.InvariantCulture), false)),
            CancellationToken.None);

        await _headers.Received(1).SaveValuesAsync(
            DocumentId,
            Arg.Is<IReadOnlyDictionary<int, DocumentHeaderValueData>>(d => d[_permit.Id].ValueRegistryEntryId == entryId),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [InlineData("nonMember")]
    [InlineData("inactiveGroup")]
    [InlineData("deny")]
    public async Task PATCH_група_запис_поза_складом_неактивна_група_чи_Deny_дає_ту_саму_відповідь_lookupEntryMissing(string kind)
    {
        const long entryId = 777;
        const int memberRegistry = PermitRegistryDefId + 1;
        _groups.WithGroup(
            PermitRegistryDefId,
            kind == "nonMember" ? [memberRegistry + 1] : [memberRegistry],
            isActive: kind != "inactiveGroup");
        if (kind == "deny")
        {
            _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
                .Returns(new AccessBuilder { UserId = 9 }
                    .Permission("Document.View").Permission("Registry.View")
                    .Grant(ResourceKind.Project, ProjectId, GrantLevel.Write)
                    .Deny(ResourceKind.Registry, memberRegistry)
                    .Build());
        }

        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => PatchWith(EntryOf(entryId, memberRegistry)).HandleAsync(
            DocumentId,
            Request("v", new PatchHeaderField("Permit", entryId.ToString(System.Globalization.CultureInfo.InvariantCulture), false)),
            CancellationToken.None));

        Assert.Equal("err.ECR-HDR-0422.lookupEntryMissing", error.Details!["messageKey"]);
        await AssertNothingWrittenAsync();

        // ПОВНИЙ details і текст збігаються з відповіддю на запис, якого немає (членство не розкривається).
        var empty = Substitute.For<IRegistryStore>();
        empty.FindEntryStandingsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new List<RegistryEntryStanding>());
        var absent = await Assert.ThrowsAsync<BusinessRuleException>(() => PatchWith(empty).HandleAsync(
            DocumentId,
            Request("v", new PatchHeaderField("Permit", entryId.ToString(System.Globalization.CultureInfo.InvariantCulture), false)),
            CancellationToken.None));
        Assert.Equal(absent.ErrorCode, error.ErrorCode);
        Assert.Equal(absent.Message, error.Message);
        Assert.Equal(
            System.Text.Json.JsonSerializer.Serialize(absent.Details),
            System.Text.Json.JsonSerializer.Serialize(error.Details));
    }

    // ── Решення людини 25.10 («Так, вимагати»): вибір запису Lookup у шапці потребує Registry.View (глобально, у проєкті
    // документа чи грант Read на реєстр); без нього - lookupEntryMissing, побайтно як для неіснуючого запису.
    // Мутація: прибрати перевірку View в LookupTargetMatcher.Belongs - червоніють тести «без View».

    private void ViewCase(
        string[]? globalPermissions = null,
        string[]? scopedPermissions = null,
        int scopedProject = ProjectId,
        Dictionary<string, GrantLevel>? extraGrants = null,
        string[]? denies = null)
    {
        var grants = new Dictionary<string, GrantLevel> { [$"Project:{ProjectId}"] = GrantLevel.Write };
        foreach (var (key, level) in extraGrants ?? [])
        {
            grants[key] = level;
        }

        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(new AccessProfile
        {
            OwnerScopedProjectIds = new HashSet<int>(),
            CacheKey = "hdr-view", UserId = 9, SecurityStamp = "s",
            Permissions = new HashSet<string>(["Document.View", .. globalPermissions ?? []]),
            Grants = grants,
            Denies = new HashSet<string>(denies ?? []), RoleIds = new HashSet<int>(),
            Scoped = scopedPermissions is null
                ? new Dictionary<int, ScopedProjectAccess>()
                : new Dictionary<int, ScopedProjectAccess>
                {
                    [scopedProject] = new(
                        new Dictionary<string, GrantLevel>(), new HashSet<string>(), new HashSet<int>(),
                        new HashSet<string>(scopedPermissions)) { RegistryView = scopedPermissions.Contains("Registry.View") },
                },
        });
    }

    private async Task<BusinessRuleException> PatchPermitRefusedAsync(IRegistryStore registries)
    {
        const long entryId = 777;
        return await Assert.ThrowsAsync<BusinessRuleException>(() => PatchWith(registries).HandleAsync(
            DocumentId,
            Request("v", new PatchHeaderField("Permit", entryId.ToString(System.Globalization.CultureInfo.InvariantCulture), false)),
            CancellationToken.None));
    }

    private async Task AssertPermitSameAsAbsentAsync()
    {
        var refused = await PatchPermitRefusedAsync(EntryOf(777, PermitRegistryDefId));
        Assert.Equal("ECR-HDR-0422", refused.ErrorCode);
        Assert.Equal("err.ECR-HDR-0422.lookupEntryMissing", refused.Details!["messageKey"]);
        await AssertNothingWrittenAsync();

        var empty = Substitute.For<IRegistryStore>();
        empty.FindEntryStandingsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new List<RegistryEntryStanding>());
        var absent = await PatchPermitRefusedAsync(empty);

        Assert.Equal(absent.ErrorCode, refused.ErrorCode);
        Assert.Equal(absent.Message, refused.Message);
        Assert.Equal(
            System.Text.Json.JsonSerializer.Serialize(absent.Details),
            System.Text.Json.JsonSerializer.Serialize(refused.Details));
    }

    private async Task AssertPermitSavedAsync()
    {
        const long entryId = 777;
        var version = await VersionOfAsync([]);
        Values([], new() { [_permit.Id] = new() { ValueRegistryEntryId = entryId } });

        await PatchWith(EntryOf(entryId, PermitRegistryDefId)).HandleAsync(
            DocumentId,
            Request(version, new PatchHeaderField("Permit", entryId.ToString(System.Globalization.CultureInfo.InvariantCulture), false)),
            CancellationToken.None);

        await _headers.Received(1).SaveValuesAsync(
            DocumentId,
            Arg.Is<IReadOnlyDictionary<int, DocumentHeaderValueData>>(d => d[_permit.Id].ValueRegistryEntryId == entryId),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [InlineData("none")]
    [InlineData("scopedOtherProject")]
    [InlineData("readGrantOnOtherRegistry")]
    public async Task PATCH_без_Registry_View_існуючий_запис_дає_ту_саму_відповідь_що_й_неіснуючий(string kind)
    {
        switch (kind)
        {
            case "scopedOtherProject":
                ViewCase(scopedPermissions: ["Registry.View"], scopedProject: ProjectId + 1);
                break;
            case "readGrantOnOtherRegistry":
                ViewCase(extraGrants: new() { ["Registry:" + (PermitRegistryDefId + 1)] = GrantLevel.Read });
                break;
            default:
                ViewCase();
                break;
        }

        await AssertPermitSameAsAbsentAsync();
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task PATCH_View_і_Deny_на_реєстр_поля_дає_ту_саму_відповідь_що_й_неіснуючий()
    {
        ViewCase(globalPermissions: ["Registry.View"], denies: ["Registry:" + PermitRegistryDefId]);

        await AssertPermitSameAsAbsentAsync();
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task PATCH_з_глобальним_Registry_View_запис_приймається()
    {
        ViewCase(globalPermissions: ["Registry.View"]);

        await AssertPermitSavedAsync();
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task PATCH_scoped_оператор_з_View_на_проєкт_документа_запис_приймається()
    {
        ViewCase(scopedPermissions: ["Registry.View"]);

        await AssertPermitSavedAsync();
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task PATCH_грант_Read_на_реєстр_поля_без_View_запис_приймається()
    {
        ViewCase(extraGrants: new() { ["Registry:" + PermitRegistryDefId] = GrantLevel.Read });

        await AssertPermitSavedAsync();
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task PATCH_група_реєстр_члена_без_View_дає_lookupEntryMissing_а_з_View_приймається()
    {
        const int memberRegistry = PermitRegistryDefId + 1;
        _groups.WithGroup(PermitRegistryDefId, [memberRegistry]);

        ViewCase();
        var refused = await PatchPermitRefusedAsync(EntryOf(777, memberRegistry));
        Assert.Equal("err.ECR-HDR-0422.lookupEntryMissing", refused.Details!["messageKey"]);
        await AssertNothingWrittenAsync();

        ViewCase(globalPermissions: ["Registry.View"]);
        var version = await VersionOfAsync([]);
        Values([], new() { [_permit.Id] = new() { ValueRegistryEntryId = 777 } });
        await PatchWith(EntryOf(777, memberRegistry)).HandleAsync(
            DocumentId,
            Request(version, new PatchHeaderField("Permit", "777", false)),
            CancellationToken.None);

        await _headers.Received(1).SaveValuesAsync(
            DocumentId,
            Arg.Is<IReadOnlyDictionary<int, DocumentHeaderValueData>>(d => d[_permit.Id].ValueRegistryEntryId == 777),
            Arg.Any<CancellationToken>());
    }

    /// <summary>P2-C (прохід A): Deny на ціль-ГРУПУ поля шапки відсікає запис члена - lookupEntryMissing.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task PATCH_Deny_на_ціль_групи_поля_дає_lookupEntryMissing_для_запису_члена()
    {
        const int memberRegistry = PermitRegistryDefId + 1;
        _groups.WithGroup(PermitRegistryDefId, [memberRegistry]);
        DenyRegistry(PermitRegistryDefId);

        var error = await PatchPermitRefusedAsync(EntryOf(777, memberRegistry));

        Assert.Equal("ECR-HDR-0422", error.ErrorCode);
        Assert.Equal("err.ECR-HDR-0422.lookupEntryMissing", error.Details!["messageKey"]);
        await AssertNothingWrittenAsync();
    }

    private void DenyRegistry(int registryDefId)
        => _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }
                .Permission("Document.View").Permission("Registry.View")
                .Grant(ResourceKind.Project, ProjectId, GrantLevel.Write)
                .Deny(ResourceKind.Registry, registryDefId)
                .Build());

    /// <summary>
    /// P2 (рішення людини 23.10: «Deny блокує і вибір запису»): Deny на ПРЯМУ ціль поля (PRM_AIR) -
    /// `lookupEntryMissing`, побайтно як для неіснуючого запису; нічого не записано.
    /// Мутація: прибрати перевірку Deny на прямому збігу в <c>LookupTargetMatcher.Belongs</c> - червоніє (200 замість 422).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task PATCH_пряма_ціль_під_Deny_дає_ту_саму_відповідь_що_й_неіснуючий_запис()
    {
        const long entryId = 777;
        DenyRegistry(PermitRegistryDefId);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => PatchWith(EntryOf(entryId, PermitRegistryDefId)).HandleAsync(
            DocumentId,
            Request("v", new PatchHeaderField("Permit", entryId.ToString(System.Globalization.CultureInfo.InvariantCulture), false)),
            CancellationToken.None));

        Assert.Equal("ECR-HDR-0422", error.ErrorCode);
        Assert.Equal("err.ECR-HDR-0422.lookupEntryMissing", error.Details!["messageKey"]);
        await AssertNothingWrittenAsync();

        var empty = Substitute.For<IRegistryStore>();
        empty.FindEntryStandingsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new List<RegistryEntryStanding>());
        var absent = await Assert.ThrowsAsync<BusinessRuleException>(() => PatchWith(empty).HandleAsync(
            DocumentId,
            Request("v", new PatchHeaderField("Permit", entryId.ToString(System.Globalization.CultureInfo.InvariantCulture), false)),
            CancellationToken.None));
        Assert.Equal(absent.ErrorCode, error.ErrorCode);
        Assert.Equal(absent.Message, error.Message);
        Assert.Equal(
            System.Text.Json.JsonSerializer.Serialize(absent.Details),
            System.Text.Json.JsonSerializer.Serialize(error.Details));
    }

    /// <summary>Deny на ІНШИЙ довідник вибору запису прямої цілі не заважає (200).</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task PATCH_пряма_ціль_Deny_на_інший_довідник_запис_приймається()
    {
        const long entryId = 777;
        DenyRegistry(PermitRegistryDefId + 5);
        var version = await VersionOfAsync([]);
        Values([], new() { [_permit.Id] = new() { ValueRegistryEntryId = entryId } });

        await PatchWith(EntryOf(entryId, PermitRegistryDefId)).HandleAsync(
            DocumentId,
            Request(version, new PatchHeaderField("Permit", entryId.ToString(System.Globalization.CultureInfo.InvariantCulture), false)),
            CancellationToken.None);

        await _headers.Received(1).SaveValuesAsync(
            DocumentId,
            Arg.Is<IReadOnlyDictionary<int, DocumentHeaderValueData>>(d => d[_permit.Id].ValueRegistryEntryId == entryId),
            Arg.Any<CancellationToken>());
    }

    /// <summary>Збіг реєстру цілі й запису (Land / звичайна ціль) - резолвер груп не кличеться.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task PATCH_збіг_реєстру_не_кличе_резолвер_груп()
    {
        const long entryId = 777;
        _groups.ThrowOnUse = true;
        var version = await VersionOfAsync([]);
        Values([], new() { [_permit.Id] = new() { ValueRegistryEntryId = entryId } });

        await PatchWith(EntryOf(entryId, PermitRegistryDefId)).HandleAsync(
            DocumentId,
            Request(version, new PatchHeaderField("Permit", entryId.ToString(System.Globalization.CultureInfo.InvariantCulture), false)),
            CancellationToken.None);

        Assert.Equal(0, _groups.Calls);
        Assert.Equal(0, _groups.EnsureFreshCalls);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task PATCH_явна_порожнеча_стирає_значення()
    {
        var before = new Dictionary<int, DocumentHeaderValueData> { [_area.Id] = new() { ValueString = "Nordfield" } };
        var version = await VersionOfAsync(before);
        Values(before, new() { [_area.Id] = DocumentHeaderValueData.Empty });

        await Patch().HandleAsync(
            DocumentId, Request(version, new PatchHeaderField("Area", null, true)), CancellationToken.None);

        await _headers.Received(1).SaveValuesAsync(
            DocumentId,
            Arg.Is<IReadOnlyDictionary<int, DocumentHeaderValueData>>(d => d[_area.Id].IsEmpty),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task PATCH_без_гранта_Write_на_проєкт_відхиляється()
    {
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Grant(ResourceKind.Project, ProjectId, GrantLevel.Read).Build());

        await Assert.ThrowsAsync<AccessDeniedException>(() => Patch().HandleAsync(
            DocumentId, Request("v", new PatchHeaderField("Area", "x", false)), CancellationToken.None));

        await AssertNothingWrittenAsync();
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task PATCH_чужого_документа_дає_404_а_не_403()
    {
        _documents.FindAsync(DocumentId, Arg.Any<PeriodKeyFilter>(), Arg.Any<CancellationToken>())
            .Returns((DocumentSummary?)null);

        var error = await Assert.ThrowsAsync<NotFoundException>(() => Patch().HandleAsync(
            DocumentId, Request("v", new PatchHeaderField("Area", "x", false)), CancellationToken.None));

        Assert.Equal("ECR-DOC-0404", error.ErrorCode);
    }

    [Theory]
    [InlineData(DocumentStatus.Submitted)]
    [InlineData(DocumentStatus.Approved)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task PATCH_шапки_поданого_чи_затвердженого_документа_відхиляється_як_комірка(DocumentStatus status)
    {
        var version = await VersionOfAsync([]);
        SheetIs(status);

        var error = await Assert.ThrowsAsync<AccessDeniedException>(() => Patch().HandleAsync(
            DocumentId, Request(version, new PatchHeaderField("Area", "x", false)), CancellationToken.None));

        Assert.Equal("ECR-ACCS-0403", error.ErrorCode);
        Assert.Equal(
            status == DocumentStatus.Approved ? "err.ECR-ACCS-0403.headerApprovedMonths" : "err.ECR-ACCS-0403.headerLocked",
            error.Details!["messageKey"]);
        Assert.Equal($"Document{status}", error.Details["reason"]);
        await AssertNothingWrittenAsync();
    }

    /// <summary>J17: 202601 is the first quarter in a project of quarters, and the refusal calls it so.</summary>
    [Theory]
    [InlineData(PeriodKind.Monthly, "01.2026")]
    [InlineData(PeriodKind.Quarterly, "Q1 2026")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Finding", "J17")]
    public async Task The_refusal_names_an_approved_period_by_the_kind_of_the_project(PeriodKind kind, string named)
    {
        _periods.FindPeriodKindAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(kind);
        var version = await VersionOfAsync([]);
        SheetIs(DocumentStatus.Approved);

        var error = await Assert.ThrowsAsync<AccessDeniedException>(() => Patch().HandleAsync(
            DocumentId, Request(version, new PatchHeaderField("Area", "x", false)), CancellationToken.None));

        Assert.EndsWith($": {named}", Assert.IsType<string>(error.Details!["sheets"]), StringComparison.Ordinal);
        Assert.EndsWith($": {named}", Assert.IsType<LocalizedText>(error.Details["sheetNames"]).Get("en"), StringComparison.Ordinal);
    }

    /// <summary>The same value again changes nothing, so an approved month doesn't refuse it; another value still does.</summary>
    [Theory]
    [InlineData("Nordfield", false)]
    [InlineData("Southfield", true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "fx-header-entry-approved-month")]
    public async Task The_same_value_of_an_approved_document_is_not_refused(string value, bool refused)
    {
        var version = await VersionOfAsync(new() { [_area.Id] = new() { ValueString = "Nordfield" } });
        SheetIs(DocumentStatus.Approved);

        var error = await Record.ExceptionAsync(() => Patch().HandleAsync(
            DocumentId, Request(version, new PatchHeaderField("Area", value, false)), CancellationToken.None));

        Assert.Equal(refused, error is AccessDeniedException);
        Assert.True(refused || error is null, error?.ToString());
        await AssertNothingWrittenAsync();
    }

    /// <summary>
    /// Симуляція відмовляє ДО блокувань — правило <see cref="EditRules"/> питається
    /// першим разом без стану аркушів.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task PATCH_у_сеансі_симуляції_відхиляється_без_блокувань()
    {
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }
                .Grant(ResourceKind.Project, ProjectId, GrantLevel.Write)
                .Build(simulation: true, simulatedFor: 44));

        var error = await Assert.ThrowsAsync<AccessDeniedException>(() => Patch().HandleAsync(
            DocumentId, Request("v", new PatchHeaderField("Area", "x", false)), CancellationToken.None));

        Assert.Equal(nameof(EditDenyReason.SimulationReadOnly), error.Details!["reason"]);
        await _workflowFacts.DidNotReceive().LockWorkflowFactsAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
        await AssertNothingWrittenAsync();
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task PATCH_коли_закрито_всі_періоди_відхиляється_а_один_закритий_не_заважає()
    {
        AddPeriod(202601, PeriodState.Closed);

        var closed = await Assert.ThrowsAsync<AccessDeniedException>(() => Patch().HandleAsync(
            DocumentId, Request("v", new PatchHeaderField("Area", "x", false)), CancellationToken.None));
        Assert.Equal(nameof(EditDenyReason.PeriodClosed), closed.Details!["reason"]);

        AddPeriod(202602, PeriodState.Open);
        var version = await VersionOfAsync([]);
        Values([], new() { [_area.Id] = new() { ValueString = "x" } });

        await Patch().HandleAsync(
            DocumentId, Request(version, new PatchHeaderField("Area", "x", false)), CancellationToken.None);

        await _headers.Received(1).SaveValuesAsync(
            DocumentId, Arg.Any<IReadOnlyDictionary<int, DocumentHeaderValueData>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task PATCH_із_застарілою_версією_дає_409_і_нічого_не_пише()
    {
        var stale = await VersionOfAsync([]);
        var current = new Dictionary<int, DocumentHeaderValueData> { [_area.Id] = new() { ValueString = "Tengiz" } };
        _headers.GetValuesAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(current);

        var error = await Assert.ThrowsAsync<ConcurrencyConflictException>(() => Patch().HandleAsync(
            DocumentId, Request(stale, new PatchHeaderField("Area", "Nordfield", false)), CancellationToken.None));

        Assert.Equal("ECR-DOC-0409", error.ErrorCode);
        Assert.Equal("err.ECR-DOC-0409.headerStale", error.Details!["messageKey"]);
        await AssertNothingWrittenAsync();
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task PATCH_без_baseVersion_дає_422()
    {
        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => Patch().HandleAsync(
            DocumentId, Request(" ", new PatchHeaderField("Area", "x", false)), CancellationToken.None));

        Assert.Equal("ECR-REQ-0422", error.ErrorCode);
        Assert.Equal("err.ECR-REQ-0422.headerBaseVersion", error.Details!["messageKey"]);
        await AssertNothingWrittenAsync();
    }

    /// <summary>
    /// Подія журналу — у ТІЙ САМІЙ транзакції, що й запис, зі старим і новим значенням.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task PATCH_пише_подію_журналу_всередині_транзакції()
    {
        var before = new Dictionary<int, DocumentHeaderValueData> { [_count.Id] = new() { ValueNumeric = 12.5000000000000000m } };
        var version = await VersionOfAsync(before);
        Values(before, new() { [_count.Id] = new() { ValueNumeric = 13m } });

        SecurityEventRecord? written = null;
        var writtenInTransaction = false;
        await _audit.WriteSecurityEventAsync(
            Arg.Do<SecurityEventRecord>(e =>
            {
                written = e;
                writtenInTransaction = _inTransaction;
            }),
            Arg.Any<CancellationToken>());

        await Patch().HandleAsync(
            DocumentId, Request(version, new PatchHeaderField("Count", 13, false)), CancellationToken.None);

        Assert.NotNull(written);
        Assert.True(writtenInTransaction, "Подія журналу записана поза транзакцією запису.");
        Assert.Equal(PatchDocumentHeaderHandler.EventType, written.EventType);
        Assert.Equal(9, written.ChangedByUserId);
        Assert.Equal("corr-1", written.CorrelationId);

        var details = System.Text.Json.JsonDocument.Parse(written.DetailsJson!).RootElement;
        Assert.Equal(DocumentId, details.GetProperty("documentId").GetInt64());
        var field = Assert.Single(details.GetProperty("fields").EnumerateArray());
        Assert.Equal("Count", field.GetProperty("code").GetString());
        Assert.Equal("12.5", field.GetProperty("oldValue").GetString());
        Assert.Equal("13", field.GetProperty("newValue").GetString());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task PATCH_того_самого_значення_не_пише_журналу_й_не_ставить_перерахунку()
    {
        AddPeriod(202601, PeriodState.Open);
        var before = new Dictionary<int, DocumentHeaderValueData> { [_area.Id] = new() { ValueString = "Nordfield" } };
        var version = await VersionOfAsync(before);
        Values(before, before);

        var result = await Patch().HandleAsync(
            DocumentId, Request(version, new PatchHeaderField("Area", "Nordfield", false)), CancellationToken.None);

        Assert.Equal(version, result.Version);
        await AssertNothingWrittenAsync();
    }

    /// <summary>
    /// L1-17: PATCH шапки з грантом Write, але БЕЗ <c>Calculation.Recalculate</c>, ставить перерахунок без витіснення
    /// (Coalesced). До виправлення завжди Exclusive — обхід права на витіснення чужого виконуваного перерахунку.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task L1_17_PATCH_без_Calculation_Recalculate_ставить_перерахунок_без_витіснення()
    {
        AddPeriod(202603, PeriodState.Open);

        var version = await VersionOfAsync([]);
        Values([], new() { [_area.Id] = new() { ValueString = "Tengiz" } });

        await Patch().HandleAsync(
            DocumentId, Request(version, new PatchHeaderField("Area", "Tengiz", false)), CancellationToken.None);

        await _jobs.DidNotReceiveWithAnyArgs().EnqueueExclusiveAsync<IRecalculationJob>(
            default!, default, default, default);
        await _jobs.Received(1).EnqueueCoalescedAsync<IRecalculationJob>(
            RecalculateDocumentHandler.TargetOf(DocumentId, new PeriodKey(202603)), Arg.Any<object?>(), Arg.Any<CancellationToken>(), 9);
    }

    /// <summary>
    /// <c>HDR.*</c> читають формули — після зміни шапки перераховуються всі
    /// періоди, куди перерахунок має право писати, і лише вони.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task PATCH_ставить_повний_перерахунок_на_кожен_відкритий_період_і_лише_на_них()
    {
        // ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §1.2): закритий період відмовляє лише ПОЗА вікном проєкту.
        _periods.FindRecalculationWindowAsync(DocumentId, Arg.Any<CancellationToken>())
            .Returns(Ecr.Application.Calculations.RecalculationWindowState.Ended);

        // L1-17: витіснення (Exclusive) — лише для власника Calculation.Recalculate.
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }
                .Permission("Document.View").Permission("Registry.View")
                .Permission("Calculation.Recalculate")
                .Grant(ResourceKind.Project, ProjectId, GrantLevel.Write)
                .Build());

        AddPeriod(202601, PeriodState.Closed);
        AddPeriod(202602, PeriodState.Grace);
        AddPeriod(202603, PeriodState.Open);
        AddPeriod(202604, PeriodState.Scheduled);

        var version = await VersionOfAsync([]);
        Values([], new() { [_area.Id] = new() { ValueString = "Tengiz" } });

        var enqueuedInTransaction = false;
        var targets = new List<string>();
        _jobs.EnqueueExclusiveAsync<IRecalculationJob>(
                Arg.Do<string>(t =>
                {
                    targets.Add(t);
                    enqueuedInTransaction |= _inTransaction;
                }),
                Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns("IRecalculationJob#1");

        await Patch().HandleAsync(
            DocumentId, Request(version, new PatchHeaderField("Area", "Tengiz", false)), CancellationToken.None);

        Assert.Equal(
            [
                RecalculateDocumentHandler.TargetOf(DocumentId, new PeriodKey(202602)),
                RecalculateDocumentHandler.TargetOf(DocumentId, new PeriodKey(202603)),
            ],
            targets);
        Assert.False(enqueuedInTransaction, "Quartz: перерахунок поставлено до коміту — задача прочитала б стару шапку.");
        await _jobs.Received(2).EnqueueExclusiveAsync<IRecalculationJob>(
            Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), 9);
    }

    /// <summary>
    /// R9-F2 / F2-01 (MI-02 (в)): черга в базі — задачі перерахунку ставляться ВСЕРЕДИНІ транзакції запису шапки,
    /// після запису й журналу; Quartz — після коміту.
    /// </summary>
    /// <remarks>
    /// ⛔ Доти постановка йшла після коміту завжди: kill чи збій постановки лишав нову шапку без перерахунку, а
    /// сторож свіжості правки шапки не бачить (не <c>aud.CellChange</c>) — подання проходило зі старими <c>HDR.*</c>.
    /// Мутації: у режимі бази поставити після коміту — рядок <c>true</c> червоний; у Quartz — всередину — <c>false</c>.
    /// </remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "MI-02")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task F2_01_перерахунок_після_правки_шапки_ставиться_в_транзакції_лише_коли_черга_в_ній(bool enlists)
    {
        _jobs.EnlistsInCallerTransaction.Returns(enlists);
        AddPeriod(202602, PeriodState.Grace);
        AddPeriod(202603, PeriodState.Open);

        var version = await VersionOfAsync([]);
        Values([], new() { [_area.Id] = new() { ValueString = "Tengiz" } });

        var events = new List<string>();
        await _audit.WriteSecurityEventAsync(Arg.Do<SecurityEventRecord>(_ => events.Add("audit")), Arg.Any<CancellationToken>());
        await _uow.SaveChangesAsync(Arg.Do<CancellationToken>(_ => events.Add("save")));
        _jobs.EnqueueCoalescedAsync<IRecalculationJob>(
                Arg.Do<string>(_ => events.Add(_inTransaction ? "enqueue:tx" : "enqueue:after")),
                Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns("IRecalculationJob#1");

        await Patch().HandleAsync(
            DocumentId, Request(version, new PatchHeaderField("Area", "Tengiz", false)), CancellationToken.None);

        // Обидва періоди, усі в одному режимі, і в обох режимах — після запису шапки й журналу.
        var mode = enlists ? "enqueue:tx" : "enqueue:after";
        Assert.Equal(["audit", "save", mode, mode], events);
    }

    /// <summary>
    /// R9-F2 / F2-01: черга в базі — збій постановки ВІДКОЧУЄ правку шапки (виняток виходить із тіла транзакції),
    /// а не лишає її зафіксованою без перерахунку.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "MI-02")]
    public async Task F2_01_збій_постановки_в_режимі_бази_виходить_із_тіла_транзакції()
    {
        _jobs.EnlistsInCallerTransaction.Returns(true);
        AddPeriod(202603, PeriodState.Open);

        var version = await VersionOfAsync([]);
        Values([], new() { [_area.Id] = new() { ValueString = "Tengiz" } });

        bool? failedInTransaction = null;
        _jobs.EnqueueCoalescedAsync<IRecalculationJob>(
                Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns<string>(_ =>
            {
                failedInTransaction = _inTransaction;
                throw new TimeoutException("itg.JobProgress");
            });

        await Assert.ThrowsAsync<TimeoutException>(() => Patch().HandleAsync(
            DocumentId, Request(version, new PatchHeaderField("Area", "Tengiz", false)), CancellationToken.None));

        Assert.True(failedInTransaction, "Збій постановки стався поза транзакцією — шапка лишилась би без перерахунку.");
    }

    /// <summary>
    /// B35 W-2: відповідь <c>PATCH</c> шапки несе КОЖНУ поставлену задачу перерахунку з її періодом — річний документ
    /// (12 відкритих місяців) дає 12 задач. Доти задачі відкидалися, і клієнт не знав, коли перечитати формули над
    /// <c>HDR.*</c> (старі значення до F9). В обох режимах черги (у транзакції і після коміту).
    /// </summary>
    /// <remarks>
    /// Мутації: не повертати id з <c>EnqueueRecalculationAsync</c> (порожній перелік) — червоний; узяти період не тієї
    /// задачі — червоний; у режимі бази не скинути перелік на повторі тіла транзакції — див. окремий тест нижче.
    /// </remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task B35_PATCH_повертає_задачу_перерахунку_на_кожен_період_річного_документа(bool enlists)
    {
        _jobs.EnlistsInCallerTransaction.Returns(enlists);
        for (var month = 1; month <= 12; month++)
        {
            AddPeriod(202600 + month, PeriodState.Open);
        }

        var version = await VersionOfAsync([]);
        Values([], new() { [_area.Id] = new() { ValueString = "Tengiz" } });
        _jobs.EnqueueCoalescedAsync<IRecalculationJob>(
                Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns(call => "IRecalculationJob#" + call.ArgAt<string>(0));

        var result = await Patch().HandleAsync(
            DocumentId, Request(version, new PatchHeaderField("Area", "Tengiz", false)), CancellationToken.None);

        var expected = Enumerable.Range(1, 12)
            .Select(month => new HeaderRecalculationJobDto(
                "IRecalculationJob#" + RecalculateDocumentHandler.TargetOf(DocumentId, new PeriodKey(202600 + month)),
                202600 + month))
            .ToList();
        Assert.NotNull(result.RecalculationJobs);
        Assert.Equal(expected, result.RecalculationJobs);
    }

    /// <summary>
    /// B35 W-2: задачі лише для періодів, куди перерахунок має право писати (закритий і запланований — без задачі);
    /// витіснення (Exclusive) повертає id так само, як Coalesced.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task B35_PATCH_повертає_задачі_лише_відкритих_періодів_і_для_Exclusive()
    {
        // ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §1.2): закритий період відмовляє лише ПОЗА вікном проєкту.
        _periods.FindRecalculationWindowAsync(DocumentId, Arg.Any<CancellationToken>())
            .Returns(Ecr.Application.Calculations.RecalculationWindowState.Ended);

        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }
                .Permission("Document.View").Permission("Registry.View")
                .Permission("Calculation.Recalculate")
                .Grant(ResourceKind.Project, ProjectId, GrantLevel.Write)
                .Build());
        AddPeriod(202601, PeriodState.Closed);
        AddPeriod(202602, PeriodState.Grace);
        AddPeriod(202603, PeriodState.Open);
        AddPeriod(202604, PeriodState.Scheduled);

        var version = await VersionOfAsync([]);
        Values([], new() { [_area.Id] = new() { ValueString = "Tengiz" } });
        _jobs.EnqueueExclusiveAsync<IRecalculationJob>(
                Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns("IRecalculationJob#41", "IRecalculationJob#42");

        var result = await Patch().HandleAsync(
            DocumentId, Request(version, new PatchHeaderField("Area", "Tengiz", false)), CancellationToken.None);

        Assert.NotNull(result.RecalculationJobs);
        Assert.Equal(
            [new HeaderRecalculationJobDto("IRecalculationJob#41", 202602),new HeaderRecalculationJobDto("IRecalculationJob#42", 202603)],
            result.RecalculationJobs);
    }

    /// <summary>
    /// ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §1.2, §6 п. 2): у відкритому вікні проєкту зміна шапки
    /// ставить перерахунок і на місяць, ЗАКРИТИЙ для вводу; запланований — ні.
    /// </summary>
    /// <remarks>Мутація (локально): <c>RecalculationWritePolicy.Check</c> відмовляє за самим <c>Closed</c> — 202601 зникає, червоний.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "RECALC-WINDOW")]
    public async Task PATCH_у_вікні_проєкту_ставить_перерахунок_і_на_закритий_для_вводу_місяць()
    {
        AddPeriod(202601, PeriodState.Closed);
        AddPeriod(202603, PeriodState.Open);
        AddPeriod(202604, PeriodState.Scheduled);

        var version = await VersionOfAsync([]);
        Values([], new() { [_area.Id] = new() { ValueString = "Tengiz" } });
        _jobs.EnqueueCoalescedAsync<IRecalculationJob>(
                Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns("IRecalculationJob#51", "IRecalculationJob#52");

        var result = await Patch().HandleAsync(
            DocumentId, Request(version, new PatchHeaderField("Area", "Tengiz", false)), CancellationToken.None);

        Assert.Equal([202601, 202603], result.RecalculationJobs!.Select(j => j.PeriodKey));
    }

    /// <summary>
    /// B35 W-2: правка без змін нічого не ставить — перелік ПОРОЖНІЙ (не <c>null</c>: <c>null</c> лишається за
    /// <c>GET</c>, який задач не ставить узагалі).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task B35_PATCH_без_змін_повертає_порожній_перелік_задач_а_GET_null()
    {
        AddPeriod(202601, PeriodState.Open);
        var before = new Dictionary<int, DocumentHeaderValueData> { [_area.Id] = new() { ValueString = "Nordfield" } };
        var version = await VersionOfAsync(before);
        Values(before, before);

        var result = await Patch().HandleAsync(
            DocumentId, Request(version, new PatchHeaderField("Area", "Nordfield", false)), CancellationToken.None);

        Assert.NotNull(result.RecalculationJobs);
        Assert.Empty(result.RecalculationJobs);

        _headers.GetValuesAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(before);
        Assert.Null((await Get().HandleAsync(DocumentId, CancellationToken.None)).RecalculationJobs);
    }

    /// <summary>
    /// B35 W-2: стратегія виконання може повторити тіло транзакції — задачі відкоченої спроби (їхні рядки черги
    /// відкотилися разом із нею) не потрапляють у відповідь, лише задачі зафіксованої спроби.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task B35_повтор_тіла_транзакції_не_дублює_задачі_у_відповіді()
    {
        _jobs.EnlistsInCallerTransaction.Returns(true);
        AddPeriod(202603, PeriodState.Open);

        var version = await VersionOfAsync([]);
        // Обидві спроби читають шапку ДО правки (перша відкотилася), відповідь — після.
        _headers.GetValuesAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(
            new Dictionary<int, DocumentHeaderValueData>(),
            new Dictionary<int, DocumentHeaderValueData>(),
            new Dictionary<int, DocumentHeaderValueData> { [_area.Id] = new() { ValueString = "Tengiz" } });
        _jobs.EnqueueCoalescedAsync<IRecalculationJob>(
                Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns("IRecalculationJob#1", "IRecalculationJob#2");

        // Тіло виконується двічі, як за повтору SqlServerRetryingExecutionStrategy.
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var body = call.ArgAt<Func<CancellationToken, Task>>(0);
                await body(call.ArgAt<CancellationToken>(1));
                await body(call.ArgAt<CancellationToken>(1));
            });

        var result = await Patch().HandleAsync(
            DocumentId, Request(version, new PatchHeaderField("Area", "Tengiz", false)), CancellationToken.None);

        Assert.NotNull(result.RecalculationJobs);
        Assert.Equal([new HeaderRecalculationJobDto("IRecalculationJob#2", 202603)], result.RecalculationJobs);
    }
}
