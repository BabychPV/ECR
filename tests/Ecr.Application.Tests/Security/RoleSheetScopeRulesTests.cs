// tests/Ecr.Application.Tests/Security/RoleSheetScopeRulesTests.cs
using Ecr.Application.Documents;
using Ecr.Application.Documents.EditAssignments;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Security;

/// <summary>P-1201-LIMITS: заступник і супервізор на окремі аркуші й місяці в чистих правилах (AC-0, AC-2).</summary>
/// <remarks>
/// ⛔ МУТАЦІЇ (кожна — окремий прогін, «build OK») — у <c>AccessProfile.DocumentRoleLayers</c>: прибрати <c>IsOwnerScoped</c> /
/// <c>IsIntegrationWriter</c> / <c>DeniesProject</c> / <c>IsDocumentRole</c>; у <c>DocumentRoleLevelAt</c>: <c>AppliesToColumn</c> →
/// усі шари, <c>ownRightsOnly</c>, дрібніший грант; <c>AppliesToColumn</c> без місяця / без <c>MonthsArePeriods</c>; <c>ApprovesAt</c> і
/// <c>ActsAsDeputyAt</c> без області; <c>OnlyAddsDocumentRole</c> → <c>false</c>; <c>ForOtherOwner</c> → <c>this</c>.
/// </remarks>
public sealed class RoleSheetScopeRulesTests
{
    private const int Project = AccessBuilder.ProjectId;
    private const int Me = 7;
    private const int Owner = 99;
    private static readonly PeriodKey Nov = new(202611);
    private static readonly PeriodKey Oct = new(202610);

    private static CellAccessContext Cell(
        string? sheet = "S03", PeriodKey? period = null, DocumentStatus status = DocumentStatus.Draft, byte? month = null, int owner = Owner)
        => AccessBuilder.Cell(sheet: status) with
        {
            DocumentOwnerUserId = owner, SheetCode = sheet, Period = period ?? Nov, ColumnMonth = month,
        };

    private static NarrowedAccess Layer(
        bool deputy = true, bool approver = true, bool months = true, PeriodKey? from = null, PeriodKey? to = null,
        Dictionary<string, GrantLevel>? grants = null, string[]? sheets = null, HashSet<string>? denies = null)
        => new(
            (sheets ?? ["S03"]).ToHashSet(StringComparer.Ordinal), from ?? Nov, to ?? Nov, grants ?? [], denies ?? [],
            new HashSet<int> { 3 }, new HashSet<string> { "Document.View", "Document.Reopen" })
        {
            ActsAsDeputy = deputy, ApprovesAny = approver, MonthsArePeriods = months,
        };

    private static AccessProfile Profile(
        NarrowedAccess[] layers, GrantLevel? projectGrant = null, bool ownerScoped = true, bool integration = false,
        HashSet<string>? permissions = null, HashSet<string>? denies = null)
        => new()
        {
            CacheKey = "k",
            UserId = Me,
            SecurityStamp = "s",
            Permissions = permissions ?? [],
            Grants = projectGrant is { } level
                ? new Dictionary<string, GrantLevel> { [$"{ResourceKind.Project}:{Project}"] = level }
                : new Dictionary<string, GrantLevel>(),
            Denies = denies ?? [],
            RoleIds = new HashSet<int>(),
            IsIntegrationWriter = integration,
            OwnerScopedProjectIds = ownerScoped ? new HashSet<int> { Project } : new HashSet<int>(),
            Scoped = new Dictionary<int, ScopedProjectAccess>
            {
                [Project] = new(
                    new Dictionary<string, GrantLevel>(), new HashSet<string>(), new HashSet<int>(), new HashSet<string>())
                {
                    Narrowed = layers,
                },
            },
        };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1201-LIMITS")]
    public void В_області_заповнює_подає_погоджує_повертає_поза_нею_нічого()
    {
        var deputy = Profile([Layer()]);

        Assert.Equal(GrantLevel.Submit, EditRules.Effective(deputy, Cell()));
        Assert.True(EditRules.CanEdit(deputy, Cell()).IsAllowed);
        Assert.True(EditRules.CanSubmit(deputy, Cell(), hasBlockingErrors: false).IsAllowed);
        Assert.True(EditRules.CanApprove(deputy, Cell(status: DocumentStatus.Submitted)).IsAllowed);
        Assert.True(EditRules.CanReopen(deputy, Cell(status: DocumentStatus.Approved)).IsAllowed);
        Assert.True(deputy.SeesDocumentAt(Project, Owner, 1, "S03", Nov));

        foreach (var outside in new[] { Cell("S04"), Cell(sheet: null), Cell(period: Oct), Cell() with { Period = null } })
        {
            Assert.Equal(GrantLevel.None, EditRules.Effective(deputy, outside));
            Assert.False(EditRules.CanEdit(deputy, outside).IsAllowed);
            Assert.False(EditRules.CanSubmit(deputy, outside, hasBlockingErrors: false).IsAllowed);
            Assert.False(EditRules.CanApprove(deputy, outside with { SheetStatus = DocumentStatus.Submitted }).IsAllowed);
            Assert.False(EditRules.CanReopen(deputy, outside with { SheetStatus = DocumentStatus.Approved }).IsAllowed);
        }

        // Подане й затверджене замкнене і заступникові (b26); проєкт цілком — не його.
        Assert.False(EditRules.CanEdit(deputy, Cell(status: DocumentStatus.Submitted)).IsAllowed);
        Assert.False(deputy.SeesDocumentsOf(Project));
        Assert.False(deputy.RoleGrantsApplyIn(Project, Owner));
        Assert.False(deputy.ApprovesAnyIn(Project));
        Assert.False(deputy.ActsAsDeputyIn(Project));
        Assert.Equal(GrantLevel.None, deputy.ProjectLevelForDocument(Project, Owner));
        Assert.Equal(GrantLevel.None, deputy.FillLevelForDocument(Project, Owner, documentId: 1));
        Assert.False(EditAssignmentAccess.CanIssue(deputy, Project, Owner, projectReadOnly: false));
        Assert.False(EditAssignmentAccess.CanReview(deputy, Project, Owner, projectReadOnly: false));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1201-LIMITS")]
    public void Супервізор_в_області_читає_і_погоджує_але_не_заповнює_і_власної_роботи_не_погоджує()
    {
        var supervisor = Profile([Layer(deputy: false)]);
        var submitted = Cell(status: DocumentStatus.Submitted);

        Assert.Equal(GrantLevel.Read, EditRules.Effective(supervisor, Cell()));
        Assert.False(EditRules.CanEdit(supervisor, Cell()).IsAllowed);
        Assert.False(EditRules.CanSubmit(supervisor, Cell(), hasBlockingErrors: false).IsAllowed);
        Assert.True(EditRules.CanApprove(supervisor, submitted).IsAllowed);
        Assert.False(EditRules.CanApprove(supervisor, submitted with { WorksOnSheetAsParticipant = true }).IsAllowed);
        Assert.True(EditRules.CanApprove(Profile([Layer()]), submitted with { WorksOnSheetAsParticipant = true }).IsAllowed);

        // Заступник лише на S04 не знімає заборони «власна робота» на S03, де людина — лише супервізор.
        var both = Profile([Layer(deputy: false), Layer(sheets: ["S04"])]);
        Assert.False(EditRules.CanApprove(both, submitted with { WorksOnSheetAsParticipant = true }).IsAllowed);
        Assert.False(both.ActsAsDeputyAt(Project, "S03", Nov));
        Assert.True(both.ActsAsDeputyAt(Project, "S04", Nov));
        Assert.True(both.ApprovesAt(Project, "S04", Nov));
        Assert.False(both.ApprovesAt(Project, "S05", Nov));

        // Погоджує лише там, де погоджує роль саме цієї області: заступник без погодження на S04 — ні, хоч супервізор на S03 — так.
        var mixed = Profile([Layer(deputy: false), Layer(approver: false, sheets: ["S04"])]);
        Assert.True(EditRules.CanApprove(mixed, submitted).IsAllowed);
        Assert.False(EditRules.CanApprove(mixed, Cell("S04", status: DocumentStatus.Submitted)).IsAllowed);

        // Заступник без права погодження — не погоджує.
        Assert.False(EditRules.CanApprove(Profile([Layer(approver: false)]), submitted).IsAllowed);
        Assert.False(Profile([Layer(approver: false)]).ApprovesSomewhereIn(Project));
        Assert.True(supervisor.ApprovesSomewhereIn(Project));
        Assert.True(supervisor.ApprovesSomewhereIn(Project, Nov));
        Assert.False(supervisor.ApprovesSomewhereIn(Project, Oct));
        Assert.False(supervisor.ActsAsDeputySomewhereIn(Project, Nov));
        Assert.True(both.ActsAsDeputySomewhereIn(Project, Nov));
        Assert.False(both.ActsAsDeputySomewhereIn(Project, Oct));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1201-LIMITS")]
    public void Закрито_у_Legacy_для_інтеграції_із_забороною_і_без_пари_прав()
    {
        Assert.Equal(GrantLevel.None, EditRules.Effective(Profile([Layer()], ownerScoped: false), Cell()));
        Assert.False(Profile([Layer()], ownerScoped: false).SeesDocument(Project, Owner, documentId: 1));
        Assert.False(Profile([Layer()], integration: true).HasDocumentRoleScopeIn(Project));
        Assert.False(Profile([Layer()], permissions: [AccessProfile.AdministerAllPermission]).HasDocumentRoleScopeIn(Project));
        Assert.False(Profile([Layer()], integration: true).ApprovesAt(Project, "S03", Nov));

        var denied = Profile([Layer()], denies: [$"{ResourceKind.Project}:{Project}"]);
        Assert.False(denied.SeesDocument(Project, Owner, documentId: 1));
        Assert.False(denied.ApprovesAt(Project, "S03", Nov));
        Assert.Equal(GrantLevel.None, EditRules.Effective(denied, Cell()));
        Assert.Equal(
            GrantLevel.None,
            EditRules.Effective(Profile([Layer()], denies: [$"{ResourceKind.Sheet}:{AccessBuilder.SheetId}"]), Cell()));

        // Звужена роль без пари прав (напр. Auditor: лише ViewAll) — як і досі, нічого.
        var plain = Profile([Layer(deputy: false, approver: false)]);
        Assert.False(plain.SeesDocument(Project, Owner, documentId: 1));
        Assert.Equal(GrantLevel.None, EditRules.Effective(plain, Cell()));
        Assert.Empty(plain.ProjectsSeenWithinScope());

        // Дрібніший грант САМОЇ ролі точково звужує; ширший — не підвищує.
        Assert.Equal(GrantLevel.Read, EditRules.Effective(Profile([Layer(grants: new() { [$"{ResourceKind.Column}:{AccessBuilder.ColumnId}"] = GrantLevel.Read })]), Cell()));
        Assert.Equal(GrantLevel.Submit, EditRules.Effective(Profile([Layer(grants: new() { [$"{ResourceKind.Sheet}:{AccessBuilder.SheetId}"] = GrantLevel.Manage })]), Cell()));
        Assert.Equal(GrantLevel.Read, EditRules.Effective(Profile([Layer()]), Cell() with { OwnRightsOnly = true }));
    }

    /// <summary>AC-2: власний доступ не розширено (чужі документи) і не звужено (власний документ, ознаки обмежень).</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1201-LIMITS")]
    public void Власного_доступу_роль_не_розширює_і_не_звужує()
    {
        var mine = Profile([Layer(deputy: false)], GrantLevel.Manage, permissions: ["Document.View", "Report.ViewCampaign"]);
        var without = Profile([], GrantLevel.Manage, permissions: ["Document.View", "Report.ViewCampaign"]);

        // Чужий документ: власний Manage там не діє — лише Read супервізора в області.
        Assert.Equal(GrantLevel.Read, EditRules.Effective(mine, Cell()));
        Assert.Equal(GrantLevel.None, EditRules.Effective(mine, Cell("S04")));

        // Власний документ: повний власний рівень і поза областю, і після строку (профіль без шару) — той самий.
        foreach (var context in new[] { Cell(owner: Me), Cell("S04", owner: Me), Cell(period: Oct, owner: Me), Cell(month: 3, owner: Me) })
        {
            Assert.Equal(EditRules.Effective(without, context), EditRules.Effective(mine, context));
            Assert.Equal(GrantLevel.Manage, EditRules.Effective(mine, context));
        }

        Assert.Equal(GrantLevel.None, EditRules.Effective(without, Cell()));
        Assert.True(mine.SeesOnlyOwnDocumentsIn(Project));

        // R3: межі рахуються (шар — обмеження, закрито), але власного документа не ховають нічого.
        var (snapshot, _, _, _, _) = Build();
        foreach (var period in new[] { Nov, Oct })
        {
            Assert.Empty(DocumentReadScope.For(mine, Project, snapshot, Me, documentId: 1).InPeriod(period).HiddenSheetCodes());
        }

        Assert.True(DocumentSheetVisibility.HasRestrictionsWhereGrantsApply(
            Profile([Layer(denies: [$"{ResourceKind.Sheet}:999"])], GrantLevel.Manage)));
        Assert.Equal([Project], mine.ProjectsSeenWithinScope());
        Assert.Contains(Project, ListDocumentsHandler.ListedProjects(mine, "Document.View"));
        Assert.DoesNotContain(Project, ListDocumentsHandler.ReadableProjects(mine, "Document.View"));
    }

    /// <summary>
    /// R3 (огляд): чужий документ звужена роль відкриває лише з аркушем області В СКЛАДІ і в її періоді; без складу — ніде.
    /// Шар ролі заступника чи супервізора — обмеження для швидких шляхів «без меж» у будь-якому розгортанні (і Legacy).
    /// </summary>
    /// <remarks>
    /// ⛔ МУТАЦІЇ («build OK»): <c>SeesDocument</c> з <c>HasDocumentRoleScopeIn</c>; <c>SeesWithinRoleScope</c> без перевірки аркуша /
    /// періоду / порожнього складу; <c>SeesDocumentAt</c> без аркуша; <c>RoleScopeSheets</c> без періоду; <c>HasRoleRestrictions</c> і
    /// <c>SeesAllSheets</c> знову пропускають шар без грантів і заборон.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1201-LIMITS")]
    public void Чужий_документ_лише_з_аркушем_області_в_складі_і_закрито_для_швидких_шляхів()
    {
        var deputy = Profile([Layer()]);

        Assert.False(deputy.SeesDocument(Project, Owner, documentId: 1));
        Assert.True(deputy.SeesWithinRoleScope(Project, ["S04", "S03"], Nov));
        Assert.True(deputy.SeesWithinRoleScope(Project, ["S03"], null));
        Assert.False(deputy.SeesWithinRoleScope(Project, ["S04"], Nov));
        Assert.False(deputy.SeesWithinRoleScope(Project, ["S03"], Oct));
        Assert.False(deputy.SeesWithinRoleScope(Project, [], Nov));
        var allSheets = Profile([Layer() with { SheetCodes = null }]);
        Assert.True(allSheets.SeesWithinRoleScope(Project, ["S99"], Nov));
        Assert.False(allSheets.SeesWithinRoleScope(Project, [], Nov));
        Assert.False(Profile([Layer()], ownerScoped: false).SeesWithinRoleScope(Project, ["S03"], Nov));

        Assert.True(deputy.SeesDocumentAt(Project, Owner, 1, "S03", Nov));
        Assert.False(deputy.SeesDocumentAt(Project, Owner, 1, "S04", Nov));
        Assert.False(deputy.SeesDocumentAt(Project, Owner, 1, "S03", Oct));
        Assert.False(deputy.SeesDocumentAt(Project, Owner, 1, null, Nov));

        Assert.Equal([(Project, (string?)"S03")], deputy.RoleScopeSheets([Project], Nov)!.Value.Sheets);
        var outOfPeriod = deputy.RoleScopeSheets([Project], Oct)!.Value;
        Assert.Equal([Project], outOfPeriod.ProjectIds);
        Assert.Empty(outOfPeriod.Sheets);
        Assert.Null(Profile([Layer()], ownerScoped: false).RoleScopeSheets([Project], Nov));

        // Шар ролі без грантів і заборон — і в Legacy, і в режимі власника — обмеження (закрито для будь-якого розгортання).
        foreach (var ownerScoped in new[] { false, true })
        {
            var profile = Profile([Layer()], GrantLevel.Manage, ownerScoped, permissions: ["Document.View", "Report.ViewCampaign"]);
            Assert.True(DocumentSheetVisibility.HasRestrictionsWhereGrantsApply(profile));
            Assert.True(DocumentSheetVisibility.HasRestrictions(profile));
            Assert.False(SheetVisibility.SeesAllSheets(profile));
        }
    }

    /// <summary>Річний документ: місячна колонка — лише місяця області; календар не місячний — місяці не розділяються.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1201-LIMITS")]
    public void Річний_документ_відкриває_лише_колонку_місяця_області()
    {
        var deputy = Profile([Layer()]);
        Assert.Equal(GrantLevel.Submit, EditRules.Effective(deputy, Cell(month: 11)));
        Assert.Equal(GrantLevel.None, EditRules.Effective(deputy, Cell(month: 10)));
        Assert.Equal(GrantLevel.None, EditRules.Effective(deputy, Cell(period: Oct, month: 11)));
        Assert.Equal(GrantLevel.Submit, EditRules.Effective(Profile([Layer(months: false)]), Cell(month: 10)));
        Assert.True(EditRules.CanEdit(deputy, Cell(month: 11)).IsAllowed);
        Assert.False(EditRules.CanEdit(deputy, Cell(month: 10)).IsAllowed);
        Assert.False(deputy.ActsAsDeputyAt(Project, "S03", Nov, 10));

        var (snapshot, oct, nov, plain, otherSheet) = Build();
        var scope = DocumentReadScope.For(deputy, Project, snapshot, Owner, documentId: 1);
        Assert.False(scope.CanReadColumn(nov));
        var inNov = scope.InPeriod(Nov);
        Assert.True(inNov.CanReadColumn(nov));
        Assert.True(inNov.CanReadColumn(plain));
        Assert.False(inNov.CanReadColumn(oct));
        Assert.False(inNov.CanReadColumn(otherSheet));
        Assert.Equal(["S04"], inNov.HiddenSheetCodes());
        Assert.False(scope.InPeriod(Oct).CanReadColumn(nov));

        // Межі фільтра переліку — чужого документа, хоч зразок зрізу — власний.
        var own = DocumentReadScope.For(Profile([Layer()], GrantLevel.Manage), Project, snapshot, Me, documentId: 1);
        Assert.Empty(own.InPeriod(Nov).HiddenSheetCodes());
        Assert.Equal(["S04"], own.ForOtherOwner().InPeriod(Nov).HiddenSheetCodes());

        // Цілі вибору запису: колонка видима у СВОЄМУ періоді ролі, хоч межі без періоду порожні; чужий аркуш — ні.
        Assert.Equal([501], scope.LookupRegistryIds());
    }

    private static (TemplateVersionSnapshot Snapshot, int Oct, int Nov, int Plain, int OtherSheet) Build()
    {
        var columns = new Dictionary<int, ColumnDef>();
        var s03 = Sheet(201, "S03");
        s03.AddTable(Table(301, 201, columns, (401, 10, null), (402, 11, null), (403, null, 501)));
        var s04 = Sheet(202, "S04");
        s04.AddTable(Table(302, 202, columns, (404, null, 502)));
        return (new TemplateVersionSnapshot(1, 0, [s03, s04], columns, new Dictionary<(int, string), RowDef>()), 401, 402, 403, 404);
    }

    private static SheetDef Sheet(int id, string code)
    {
        var sheet = new SheetDef(1, EcrCode.Create(code), Text(code), id);
        SetId(sheet, id);
        return sheet;
    }

    private static TableDef Table(
        int id, int sheetId, Dictionary<int, ColumnDef> index, params (int Id, byte? Month, int? Lookup)[] defs)
    {
        var table = new TableDef(sheetId, EcrCode.Create($"T{id}"), Text("T"), id, TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
        SetId(table, id);
        foreach (var (columnId, month, lookup) in defs)
        {
            var column = new ColumnDef(
                id, EcrCode.Create($"C{columnId}"), Text("C"), columnId, lookup is null ? CellDataType.Decimal : CellDataType.Lookup);
            SetId(column, columnId);
            if (month is { } m)
            {
                column.SetMonth(true, m);
            }

            if (lookup is { } registry)
            {
                typeof(ColumnDef).GetProperty(nameof(ColumnDef.LookupRegistryDefId))!.SetValue(column, registry);
            }

            table.AddColumn(column);
            index[columnId] = column;
        }

        return table;
    }

    private static LocalizedText Text(string s) => new(new Dictionary<string, string> { ["en"] = s });

    private static void SetId<T>(T e, int id) where T : Entity<int>
        => typeof(Entity<int>).GetProperty("Id")!.SetValue(e, id);
}