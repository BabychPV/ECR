// tests/Ecr.Infrastructure.Tests/Persistence/DocumentListLoadWorld.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// Two projects and three templates made for the document list tests. Template One moves to its second version from
/// <see cref="After"/>: sheet B is gone, sheet C is new, sheet D is deleted logically, the layout changes. Template Two
/// has one version without approval. Template Three is on its second version, but the document made from the first one was
/// not moved: none of its sheets is in the version of the period.
/// </summary>
internal sealed class DocumentListLoadWorld
{
    /// <summary>Last period of the old version of template One.</summary>
    public const int Before = 202606;

    /// <summary>First period of the new version of template One.</summary>
    public const int After = 202607;

    public static readonly DateTime Now = new(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc);

    private static readonly string[] UserNames = ["One", "Two", "Three"];

    public int ProjectP { get; private set; }

    public int ProjectQ { get; private set; }

    public int UserOne { get; private set; }

    public int UserTwo { get; private set; }

    /// <summary>Has no project grant: opens documents only through a handover.</summary>
    public int Participant { get; private set; }

    /// <summary>Sheet A of the old and of the new version of template One.</summary>
    public (int Old, int New) SheetA { get; private set; }

    public int SheetCNew { get; private set; }

    public string CodeC { get; private set; } = "";

    /// <summary>Project P, template One, composition moved to the new version, with a copy of sheet A.</summary>
    public long Moved { get; private set; }

    /// <summary>Project P, no own template, the same moved composition.</summary>
    public long NoTemplate { get; private set; }

    /// <summary>Project P, template Two (no approval), with a leftover approved state.</summary>
    public long NoApproval { get; private set; }

    /// <summary>Project P, template Three: the composition stayed on the old version.</summary>
    public long NotMoved { get; private set; }

    /// <summary>Project P, template One: approved, then reopened; one of its two sheets is deleted in the template.</summary>
    public long Reopened { get; private set; }

    /// <summary>Project P, template One, no sheets at all.</summary>
    public long Empty { get; private set; }

    /// <summary>Project Q, template One on the old version for the whole year.</summary>
    public long OtherOne { get; private set; }

    /// <summary>Project Q, template Two.</summary>
    public long OtherTwo { get; private set; }

    public static async Task<DocumentListLoadWorld> CreateAsync(SqlServerFixture sql)
    {
        var w = new DocumentListLoadWorld();
        await using var db = sql.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

        var users = UserNames
            .Select(n => new User($"u{n}{tag}".ToLowerInvariant(), $"{n} {tag}", AuthProvider.Local)).ToArray();
        foreach (var user in users)
        {
            user.SetPassword("not-a-real-hash");
        }

        db.Users.AddRange(users);
        await db.SaveChangesAsync();
        (w.UserOne, w.UserTwo, w.Participant) = (users[0].Id, users[1].Id, users[2].Id);

        var (one, v1) = await TemplateAsync(db, "ONE" + tag);
        var v2 = new TemplateVersion(one.Id, "2", 1, Now, v1.Id);
        v2.SetLayout(TemplateLayout.YearWithMonthColumns);
        db.TemplateVersions.Add(v2);
        var (two, w1) = await TemplateAsync(db, "TWO" + tag);
        w1.SetWorkflowMode(WorkflowMode.None);
        var (three, x1) = await TemplateAsync(db, "THREE" + tag);
        var x2 = new TemplateVersion(three.Id, "2", 1, Now, x1.Id);
        db.TemplateVersions.Add(x2);
        await db.SaveChangesAsync();

        // The order on the screen (Ordinal) differs from the order of creation and of the codes.
        var a1 = Sheet(db, v1, "A" + tag, 3);
        var b1 = Sheet(db, v1, "B" + tag, 1);
        var d1 = Sheet(db, v1, "D" + tag, 2);
        var a2 = Sheet(db, v2, "A" + tag, 2);
        var c2 = Sheet(db, v2, "C" + tag, 1);
        var d2 = Sheet(db, v2, "D" + tag, 3);
        var e1 = Sheet(db, v1, "E" + tag, 4);
        var e2 = Sheet(db, v2, "E" + tag, 4);
        var t1 = Sheet(db, w1, "A" + tag, 1);
        var x = Sheet(db, x1, "X" + tag, 1);
        Sheet(db, x2, "Y" + tag, 1);
        await db.SaveChangesAsync();
        d2.SoftDelete(1, Now);
        (w.SheetA, w.SheetCNew, w.CodeC) = ((a1.Id, a2.Id), c2.Id, "C" + tag);

        var policyId = await db.PeriodPolicies.Select(p => p.Id).FirstAsync();
        var p = Project(db, "P" + tag, v2.Id, policyId);
        var q = Project(db, "Q" + tag, v1.Id, policyId);
        await db.SaveChangesAsync();
        (w.ProjectP, w.ProjectQ) = (p.Id, q.Id);

        foreach (var project in new[] { p.Id, q.Id })
        {
            for (var month = 1; month <= 12; month++)
            {
                db.Periods.Add(new Period(project, new PeriodKey(202600 + month), (byte)month,
                    new DateOnly(2026, month, 1), new DateOnly(2026, month, DateTime.DaysInMonth(2026, month))));
            }
        }

        db.ProjectTemplates.AddRange(
            new ProjectTemplate(p.Id, one.Id, v2.Id), new ProjectTemplate(p.Id, two.Id, w1.Id),
            new ProjectTemplate(p.Id, three.Id, x2.Id),
            new ProjectTemplate(q.Id, one.Id, v1.Id), new ProjectTemplate(q.Id, two.Id, w1.Id));
        db.ProjectTemplateVersions.AddRange(
            new ProjectTemplateVersion(p.Id, one.Id, 202601, v1.Id),
            new ProjectTemplateVersion(p.Id, one.Id, After, v2.Id),
            new ProjectTemplateVersion(p.Id, two.Id, 202601, w1.Id),
            new ProjectTemplateVersion(p.Id, three.Id, 202601, x2.Id),
            new ProjectTemplateVersion(q.Id, one.Id, 202601, v1.Id),
            new ProjectTemplateVersion(q.Id, two.Id, 202601, w1.Id));
        await db.SaveChangesAsync();

        async Task<long> DocumentAsync(int project, string key, int owner, int? template, params int[] sheets)
        {
            var document = new Document(project, key + tag, owner, Now, template);
            document.SetName(new LocalizedText(new Dictionary<string, string> { ["en"] = "Name " + key }));
            foreach (var sheet in sheets)
            {
                document.IncludeSheet(sheet);
            }

            db.Documents.Add(document);
            await db.SaveChangesAsync();
            return document.Id;
        }

        w.Moved = await DocumentAsync(p.Id, "MOVED", w.UserOne, one.Id, a2.Id, b1.Id, c2.Id, e2.Id);
        w.NoTemplate = await DocumentAsync(p.Id, "NOTPL", w.UserTwo, null, a2.Id, b1.Id, c2.Id, e2.Id);
        w.NoApproval = await DocumentAsync(p.Id, "NOAPP", w.UserOne, two.Id, t1.Id);
        w.NotMoved = await DocumentAsync(p.Id, "NOTMOV", w.UserTwo, three.Id, x.Id);
        w.Reopened = await DocumentAsync(p.Id, "REOPEN", w.UserOne, one.Id, a2.Id, d2.Id);
        w.Empty = await DocumentAsync(p.Id, "EMPTY", w.UserOne, one.Id);
        w.OtherOne = await DocumentAsync(q.Id, "QONE", w.UserOne, one.Id, a1.Id, b1.Id, d1.Id, e1.Id);
        w.OtherTwo = await DocumentAsync(q.Id, "QTWO", w.UserTwo, two.Id, t1.Id);

        // Sheet E is in both versions, so in both layouts, but it is excluded from every document that has it.
        await db.DocumentSheets.Where(s => s.SheetDefId == e1.Id || s.SheetDefId == e2.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.IsIncluded, false));

        var movedA = await db.DocumentSheets.SingleAsync(s => s.DocumentId == w.Moved && s.SheetDefId == a2.Id);
        movedA.Rename(new LocalizedText(new Dictionary<string, string> { ["en"] = "Renamed A" }));
        var copy = movedA.CreateCopy(2);
        db.DocumentSheets.Add(copy);
        await db.SaveChangesAsync();
        await db.Documents.Where(d => d.Id == w.Moved)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.ModifiedByUserId, w.Participant));

        // States of the old periods stay on the sheets of the old version, states of the new ones are on the new sheets.
        State(db, w.Moved, a1.Id, Before, DocumentStatus.Approved, w.UserTwo);
        State(db, w.Moved, a1.Id, Before, DocumentStatus.Submitted, w.UserOne, copy.Id);
        State(db, w.Moved, b1.Id, Before, DocumentStatus.Rejected, w.UserTwo);
        State(db, w.Moved, a2.Id, After, DocumentStatus.Submitted, w.UserOne);
        State(db, w.Moved, a2.Id, After, DocumentStatus.Approved, w.UserOne, copy.Id);
        State(db, w.Moved, e1.Id, Before, DocumentStatus.Approved, w.UserTwo);
        State(db, w.Moved, e2.Id, After, DocumentStatus.Approved, w.UserTwo);
        State(db, w.NoTemplate, a1.Id, Before, DocumentStatus.Submitted, w.UserTwo);
        State(db, w.NoTemplate, c2.Id, After, DocumentStatus.Approved, w.UserOne);
        State(db, w.NoApproval, t1.Id, Before, DocumentStatus.Approved, w.UserOne);
        State(db, w.NotMoved, x.Id, After, DocumentStatus.Submitted, w.UserOne);
        State(db, w.Reopened, a1.Id, Before, DocumentStatus.Approved, w.UserTwo);
        State(db, w.OtherOne, b1.Id, After, DocumentStatus.Approved, w.UserTwo);

        // Approver: the latest approval event that nothing took back; else the approver of the latest approved state.
        Event(db, w.Moved, a1.Id, ApprovalAction.Approve, w.UserTwo, 1);
        Event(db, w.Moved, a1.Id, ApprovalAction.ApproveStep, w.Participant, 2);
        Event(db, w.Reopened, a1.Id, ApprovalAction.Approve, w.UserOne, 1);
        Event(db, w.Reopened, a1.Id, ApprovalAction.Reopen, w.UserOne, 2);

        // This event decides although its user does not exist: no name, not the approver of the state above.
        Event(db, w.OtherOne, a1.Id, ApprovalAction.Approve, int.MaxValue, 1);

        foreach (var (document, code) in new[] { (w.Moved, a1.Code), (w.OtherOne, a1.Code) })
        {
            var assignment = new EditAssignment(
                document, EditAssignmentSlice.Create(code, tableCode: null, monthNumber: null, periodKey: null),
                isExclusive: false, delegatedByUserId: w.UserOne, handoffId: Guid.NewGuid(), createdByUserId: w.UserOne,
                utcNow: Now, level: GrantLevel.Write);
            assignment.AddRecipient(w.Participant, w.UserOne, Now);
            db.EditAssignments.Add(assignment);
        }

        await db.SaveChangesAsync();
        return w;
    }

    public static async Task<(Template Template, TemplateVersion Version)> TemplateAsync(EcrDbContext db, string code)
    {
        var template = new Template(EcrCode.Create(code), Name(code), 1, Now);
        db.Templates.Add(template);
        await db.SaveChangesAsync();
        var version = new TemplateVersion(template.Id, "1", 1, Now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();
        return (template, version);
    }

    public static SheetDef Sheet(EcrDbContext db, TemplateVersion version, string code, int ordinal)
    {
        var sheet = new SheetDef(version.Id, EcrCode.Create(code), Name($"{code} of {version.Version}"), ordinal);
        db.SheetDefs.Add(sheet);
        return sheet;
    }

    public static Project Project(EcrDbContext db, string code, int versionId, int policyId)
    {
        var project = new Project(
            EcrCode.Create(code), Name(code), new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31),
            versionId, PeriodKind.Monthly, policyId, "Asia/Atyrau");
        db.Projects.Add(project);
        return project;
    }

    private static void State(
        EcrDbContext db, long document, int sheet, int period, DocumentStatus status, int user, long? copy = null)
    {
        var state = new ApprovalState(document, sheet, period, copy);
        state.Submit(user, Now);
        if (status == DocumentStatus.Approved)
        {
            state.Approve(user, Now.AddMinutes(1));
        }
        else if (status == DocumentStatus.Rejected)
        {
            state.Reject(user, "synthetic", Now.AddMinutes(1));
        }

        db.ApprovalStates.Add(state);
    }

    private static void Event(EcrDbContext db, long document, int sheet, ApprovalAction action, int user, int minute)
        => db.ApprovalEvents.Add(new ApprovalEvent(
            document, sheet, Before, DocumentStatus.Submitted, DocumentStatus.Approved, action, user, Now.AddMinutes(minute),
            reason: "synthetic"));

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
