// tests/Ecr.Application.Tests/Security/OwnerScopedAccessRulesTests.cs
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Security;

/// <summary>
/// P-1129-ACCESS-A/-QZ/-SUPER (дизайн §10-v2.1, -v2.3, -v2.10, -v2.16 B1): режим власника документа в чистих правилах.
/// </summary>
/// <remarks>
/// ⛔ МУТАЦІЙНІ ДОКАЗИ (кожна — окремий прогін; «build OK» у виводі):
/// (1) у <see cref="EditRules.Effective"/> прибрати перевірку <c>RoleGrantsApplyIn</c> — червоніють «чужий»/«невідомий власник»;
/// (2) у <see cref="AccessProfile.RoleGrantsApplyIn"/> прибрати гілку власника — червоніють «власник править» і «власник затверджує»;
/// (3) у <see cref="EditRules.CanApprove"/> прибрати гілку режиму власника — червоніє «власник із Submit затверджує попри роль кроку»;
/// (4) у <c>DocumentReadScope.ParticipationAt</c> не передавати місяць колонки — червоніє «виконавець березня не бачить квітня»;
/// (5) прибрати базовий Read для ViewAll без гранта (B1) — червоніють тести супервізора.
/// </remarks>
public sealed class OwnerScopedAccessRulesTests
{
    private const int Project = AccessBuilder.ProjectId;
    private const int Me = 7;
    private const int Other = 99;
    private const int StepRole = 5;

    private static readonly IReadOnlySet<int> OwnerScoped = new HashSet<int> { Project };

    private static AccessBuilder Author(bool ownerScoped = true)
        => new AccessBuilder { UserId = Me, OwnerScopedProjects = ownerScoped ? OwnerScoped : new HashSet<int>() }
            .Grant(ResourceKind.Project, Project, GrantLevel.Submit)
            .Permission("Document.View");

    private static CellAccessContext Cell(int? owner, DocumentStatus sheet = DocumentStatus.Draft)
        => AccessBuilder.Cell(sheet: sheet) with { DocumentOwnerUserId = owner };

    private static CellAccessContext SheetOf(int? owner, DocumentStatus sheet)
        => Cell(owner, sheet) with { TableDefId = 0, ColumnDefId = 0 };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public void Legacy_проєкт_без_змін_гранти_діють_у_чужому_документі()
    {
        var profile = Author(ownerScoped: false).Build();

        Assert.Equal(GrantLevel.Submit, EditRules.Effective(profile, Cell(Other)));
        Assert.Equal(GrantLevel.Submit, EditRules.Effective(profile, Cell(null)));
        Assert.True(profile.SeesDocumentsOf(Project));
        Assert.True(profile.SeesDocument(Project, Other, documentId: 1));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public void Чужий_документ_у_режимі_власника_закритий_попри_грант_ролі()
    {
        var profile = Author().Build();

        Assert.Equal(GrantLevel.None, EditRules.Effective(profile, Cell(Other)));
        Assert.Equal(EditDenyReason.NoGrant, EditRules.CanEdit(profile, Cell(Other)).Reason);
        Assert.False(profile.SeesDocumentsOf(Project));
        Assert.False(profile.SeesDocument(Project, Other, documentId: 1));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public void Невідомий_власник_закрито_за_замовчуванням()
    {
        var profile = Author().Build();

        Assert.Equal(GrantLevel.None, EditRules.Effective(profile, Cell(null)));
        Assert.False(profile.SeesDocument(Project, null, documentId: 1));
        Assert.False(EditRules.CanReadIn(profile, Project, AccessBuilder.SheetId, null, AccessBuilder.TableId, 0, null));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public void Власник_бачить_і_править_власний_документ()
    {
        var profile = Author().Build();

        Assert.Equal(GrantLevel.Submit, EditRules.Effective(profile, Cell(Me)));
        Assert.True(EditRules.CanEdit(profile, Cell(Me)).IsAllowed);
        Assert.True(profile.SeesDocument(Project, Me, documentId: 1));
        Assert.True(EditRules.CanReadIn(
            profile, Project, AccessBuilder.SheetId, null, AccessBuilder.TableId, 0, null, GrantLevel.None, Me, documentId: 1));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public void Заборона_ролі_перемагає_і_власника()
    {
        var profile = Author().Deny(ResourceKind.Sheet, AccessBuilder.SheetId).Build();

        Assert.Equal(GrantLevel.None, EditRules.Effective(profile, Cell(Me)));
        Assert.False(EditRules.IsOwnerModeApprover(profile, SheetOf(Me, DocumentStatus.Submitted)));

        // ✎ P-1201-OWNER-REOPEN: і затвердженого не повертає.
        Assert.False(EditRules.CanReopen(profile, SheetOf(Me, DocumentStatus.Approved)).IsAllowed);
        Assert.False(EditRules.CanReopen(
            Author().Deny(ResourceKind.Project, Project).Build(), SheetOf(Me, DocumentStatus.Approved)).IsAllowed);
        Assert.True(EditRules.CanReopen(Author().Build(), SheetOf(Me, DocumentStatus.Approved)).IsAllowed);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public void ViewAll_повертає_гранти_ролі_в_чужих_документах()
    {
        var profile = Author().Permission(AccessProfile.ViewAllPermission).Build();

        Assert.Equal(GrantLevel.Submit, EditRules.Effective(profile, Cell(Other)));
        Assert.True(profile.SeesDocumentsOf(Project));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-SUPER")]
    public void Супервізор_без_гранта_читає_але_не_править_чернетку()
    {
        var supervisor = Supervisor();

        Assert.Equal(GrantLevel.Read, EditRules.Effective(supervisor, Cell(Other)));
        Assert.True(supervisor.SeesDocument(Project, Other, documentId: 1));
        Assert.Equal(EditDenyReason.InsufficientGrantLevel, EditRules.CanEdit(supervisor, Cell(Other)).Reason);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-SUPER")]
    public void Супервізор_без_гранта_затверджує_але_подане_не_правит()
    {
        var supervisor = Supervisor();

        Assert.True(EditRules.CanApprove(supervisor, SheetOf(Other, DocumentStatus.Submitted), StepRole).IsAllowed);
        Assert.True(EditRules.CanReopen(supervisor, SheetOf(Other, DocumentStatus.Approved), StepRole).IsAllowed);
        Assert.True(EditRules.ReachesApproval(supervisor, SheetOf(Other, DocumentStatus.Submitted)));

        // P-1201-SUBMIT-LOCK: подане не править ніхто — ні супервізор, ні власник.
        Assert.Equal(EditDenyReason.DocumentSubmitted, EditRules.CanEdit(supervisor, Cell(Other, DocumentStatus.Submitted)).Reason);
        Assert.Equal(EditDenyReason.DocumentSubmitted, EditRules.CanEdit(Author().Build(), Cell(Me, DocumentStatus.Submitted)).Reason);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-SUPER")]
    public void ApproveAny_без_ViewAll_не_погоджує()
    {
        var profile = new AccessBuilder { UserId = Me, OwnerScopedProjects = OwnerScoped }
            .Grant(ResourceKind.Project, Project, GrantLevel.Approve)
            .Permission(AccessProfile.ApproveAnyPermission)
            .Build();

        Assert.False(EditRules.CanApprove(profile, SheetOf(Other, DocumentStatus.Submitted)).IsAllowed);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-QZ")]
    public void Власник_із_Submit_затверджує_власний_аркуш_попри_роль_кроку()
    {
        var profile = Author().Build();
        var sheet = SheetOf(Me, DocumentStatus.Submitted);

        Assert.True(EditRules.CanApprove(profile, sheet, StepRole).IsAllowed);
        Assert.True(EditRules.CanReopen(profile, sheet, StepRole).IsAllowed);
        Assert.True(EditRules.ReachesApproval(profile, sheet));
        Assert.True(EditRules.IsOwnerModeApprover(profile, sheet));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-QZ")]
    public void Учасник_з_наданням_Approve_не_погоджує_R4()
    {
        var participant = new AccessBuilder { UserId = Me, OwnerScopedProjects = OwnerScoped, Participant = true }.Build();
        var sheet = SheetOf(Other, DocumentStatus.Submitted) with { ParticipationLevel = GrantLevel.Approve };

        Assert.Equal(GrantLevel.Approve, EditRules.Effective(participant, sheet));
        Assert.False(EditRules.CanApprove(participant, sheet).IsAllowed);
        Assert.False(EditRules.ReachesApproval(participant, sheet));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-QZ")]
    public void Роль_Approver_з_грантом_не_погоджує_чужий_документ_AC4()
    {
        var approver = new AccessBuilder { UserId = Me, OwnerScopedProjects = OwnerScoped }
            .Grant(ResourceKind.Project, Project, GrantLevel.Approve)
            .Role(StepRole)
            .Build();

        Assert.False(EditRules.CanApprove(approver, SheetOf(Other, DocumentStatus.Submitted), StepRole).IsAllowed);
        Assert.False(approver.SeesDocument(Project, Other, documentId: 1));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-QZ")]
    public void Legacy_роль_кроку_й_далі_вимагається()
    {
        var profile = Author(ownerScoped: false).Grant(ResourceKind.Project, Project, GrantLevel.Approve).Build();

        Assert.False(EditRules.CanApprove(profile, SheetOf(Me, DocumentStatus.Submitted), StepRole).IsAllowed);
        Assert.False(EditRules.IsOwnerModeApprover(profile, SheetOf(Me, DocumentStatus.Submitted)));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-QZ")]
    public void Симуляція_власника_не_погоджує()
    {
        var simulated = Author().Build(simulation: true, simulatedFor: Me);

        Assert.False(EditRules.IsOwnerModeApprover(simulated, SheetOf(Me, DocumentStatus.Submitted)));
        Assert.Equal(EditDenyReason.SimulationReadOnly, EditRules.CanApprove(simulated, SheetOf(Me, DocumentStatus.Submitted)).Reason);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-QZ")]
    public void Учасник_у_чужому_документі_має_лише_рівень_надання()
    {
        var participant = Author().Build();
        var cell = Cell(Other) with { ParticipationLevel = GrantLevel.Read };

        Assert.Equal(GrantLevel.Read, EditRules.Effective(participant, cell));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-QZ")]
    public void Виконавець_березня_бачить_лише_колонку_березня_у_режимі_власника()
    {
        var snapshot = MonthSnapshot();
        var grants = new[] { new ParticipationGrant(GrantLevel.Write, "SA", "T201", null, MonthNumber: 3) };
        var executor = new AccessBuilder { UserId = Me, OwnerScopedProjects = OwnerScoped, Participant = true }.Build();

        var scope = DocumentReadScope.ForParticipant(executor, Project, snapshot, grants, documentOwnerUserId: Other, documentId: 1);

        Assert.True(scope.CanReadTable(Table));
        Assert.True(scope.CanReadColumn(KeyColumn));
        Assert.True(scope.CanReadColumn(March));
        Assert.False(scope.CanReadColumn(April));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-QZ")]
    public void Legacy_виконавець_місяця_бачить_усі_місячні_колонки_як_доти()
    {
        var snapshot = MonthSnapshot();
        var grants = new[] { new ParticipationGrant(GrantLevel.Write, "SA", "T201", null, MonthNumber: 3) };
        var executor = new AccessBuilder { UserId = Me, Participant = true }.Build();

        var scope = DocumentReadScope.ForParticipant(executor, Project, snapshot, grants, documentOwnerUserId: Other, documentId: 1);

        Assert.True(scope.CanReadColumn(April));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public void Межі_читання_власника_й_чужого_документа_різні()
    {
        var snapshot = MonthSnapshot();
        var author = Author().Build();

        Assert.True(DocumentReadScope.For(author, Project, snapshot, Me, documentId: 1).CanReadTable(Table));
        Assert.False(DocumentReadScope.For(author, Project, snapshot, Other, documentId: 1).CanReadTable(Table));
        Assert.False(DocumentReadScope.For(author, Project, snapshot).CanReadTable(Table));

        // InPeriod зберігає власника.
        Assert.True(DocumentReadScope.For(author, Project, snapshot, Me, documentId: 1).InPeriod(new PeriodKey(202603)).CanReadTable(Table));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F384")]
    public void Limits_name_the_document_they_were_made_for()
    {
        var snapshot = MonthSnapshot();
        var limits = DocumentReadScope.For(Author().Build(), Project, snapshot, Me, documentId: 17);

        Assert.Equal(17, limits.DocumentId);
        Assert.Equal(17, limits.InPeriod(new PeriodKey(202603)).DocumentId);
        Assert.Equal(17, limits.Of(snapshot).DocumentId);
        Assert.Equal(17, limits.Without([April]).DocumentId);
        Assert.Null(limits.ForOtherOwner().DocumentId);
        Assert.Null(DocumentReadScope.For(Author().Build(), Project, snapshot).DocumentId);
    }

    private static AccessProfile Supervisor()
        => new AccessBuilder { UserId = Me, OwnerScopedProjects = OwnerScoped }
            .Permission(AccessProfile.ViewAllPermission)
            .Permission(AccessProfile.ApproveAnyPermission)
            .Build();

    private const int Sheet = 101;
    private const int Table = 201;
    private const int KeyColumn = 301;
    private const int March = 303;
    private const int April = 304;

    private static TemplateVersionSnapshot MonthSnapshot()
    {
        var sheet = new SheetDef(1, EcrCode.Create("SA"), Text("A"), Sheet);
        SetId(sheet, Sheet);
        var columns = new Dictionary<int, ColumnDef>();
        var table = new TableDef(
            Sheet, EcrCode.Create("T201"), Text("T"), Table, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        SetId(table, Table);
        foreach (var (id, month) in new (int, byte?)[] { (KeyColumn, null), (March, 3), (April, 4) })
        {
            var column = new ColumnDef(
                Table, EcrCode.Create("C" + id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                Text("C"), id, CellDataType.Decimal);
            SetId(column, id);
            if (month is { } m)
            {
                column.SetMonth(true, m);
            }

            table.AddColumn(column);
            columns[id] = column;
        }

        sheet.AddTable(table);
        return new TemplateVersionSnapshot(1, 0, [sheet], columns, new Dictionary<(int, string), RowDef>());
    }

    private static LocalizedText Text(string s) => new(new Dictionary<string, string> { ["en"] = s });

    private static void SetId<T>(T e, int id) where T : Entity<int>
        => typeof(Entity<int>).GetProperty("Id")!.SetValue(e, id);
}
