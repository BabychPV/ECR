// tests/Ecr.Application.Tests/Documents/EditAssignments/ListEditAssignmentsPeriodVersionTests.cs
using Ecr.Application.Common;
using Ecr.Application.Documents.EditAssignments;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents.EditAssignments;

/// <summary>
/// ✎ B2 L4 (знахідка 9): перелік передач документа не ховає передачу на аркуш, якого немає в ЧИННІЙ версії, але який ще
/// показує період до переносу «з місяця X» (ховає лише те, що закрито ролі за знімком версії, у якій аркуш є).
/// </summary>
/// <remarks>
/// Мутаційні докази: у <see cref="ListEditAssignmentsHandler"/> повернути фільтр <c>scope.CanReadSheetCode(a.SheetCode)</c> без
/// знімків інших версій — червоніє <see cref="Передача_на_аркуш_якого_немає_у_чинній_версії_не_ховається"/>; прибрати умову
/// «код відсутній у чинній версії» — червоніє <see cref="Заборона_на_аркуш_чинної_версії_не_обходиться_старою_версією"/>.
/// </remarks>
public sealed class ListEditAssignmentsPeriodVersionTests
{
    private const long Document = 900;
    private const int CurrentVersion = 22;
    private const int OldVersion = 11;
    private const int TemplateId = 7;
    private const int Caller = 9;
    private static readonly DateTime Now = new(2026, 3, 20, 6, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Передача_на_аркуш_якого_немає_у_чинній_версії_не_ховається()
    {
        var world = new World();

        var list = await world.Handler().HandleAsync(Document, CancellationToken.None);

        var sheets = list.Assignments.Select(a => a.Slice.SheetCode).ToList();
        Assert.Contains("KEEP", sheets);
        Assert.Contains("DROPPED", sheets);   // є лише у версії 11 (період до переносу)
        Assert.Contains(null, sheets);        // передача на весь документ
        Assert.DoesNotContain("GONE", sheets); // немає в жодній версії — закрито за замовчуванням
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Заборона_на_аркуш_чинної_версії_не_обходиться_старою_версією()
    {
        // Роль не бачить аркуш KEEP: у чинній версії він є, тож рішення — за чинним знімком (у старій той самий код
        // читався б, якби не заборона, але її не обходять).
        var world = new World { DenyKeepInCurrent = true };

        var list = await world.Handler().HandleAsync(Document, CancellationToken.None);

        var sheets = list.Assignments.Select(a => a.Slice.SheetCode).ToList();
        Assert.DoesNotContain("KEEP", sheets);
        Assert.Contains("DROPPED", sheets);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Заборона_на_аркуш_старої_версії_ховає_його_передачу()
    {
        var world = new World { DenyDroppedInOld = true };

        var list = await world.Handler().HandleAsync(Document, CancellationToken.None);

        var sheets = list.Assignments.Select(a => a.Slice.SheetCode).ToList();
        Assert.DoesNotContain("DROPPED", sheets);
        Assert.Contains("KEEP", sheets);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Без_інших_версій_у_шкалі_поведінка_лишається_як_була()
    {
        var world = new World { SingleVersion = true };

        var list = await world.Handler().HandleAsync(Document, CancellationToken.None);

        // Шкала без інших версій: «DROPPED» невідомий — закрито за замовчуванням, як і до змін.
        var sheets = list.Assignments.Select(a => a.Slice.SheetCode).ToList();
        Assert.DoesNotContain("DROPPED", sheets);
        Assert.Contains("KEEP", sheets);
    }

    /// <summary>A task of a month follows the version that month stands on, whichever version the document has today.</summary>
    [Theory]
    [InlineData("none", "209901, 209903")]
    [InlineData("older", "209903")]
    [InlineData("newer", "209901")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task A_task_of_a_month_follows_the_version_of_that_month(string closed, string expected)
    {
        var world = new World { DenyKeepInOld = closed == "older", DenyKeepInCurrent = closed == "newer", Months = [209901, 209903] };

        var list = await world.Handler().HandleAsync(Document, CancellationToken.None);

        Assert.Equal(expected, string.Join(", ", list.Assignments.Select(a => a.Slice.PeriodKey)));
    }

    private sealed class World
    {
        public bool DenyKeepInOld { get; init; }

        /// <summary>One task for the sheet KEEP in each of these months, instead of those without a month.</summary>
        public int[] Months { get; init; } = [];

        public bool DenyKeepInCurrent { get; init; }

        public bool DenyDroppedInOld { get; init; }

        public bool SingleVersion { get; init; }

        public ListEditAssignmentsHandler Handler()
        {
            // Чинна версія 22: лише KEEP. Стара 11: KEEP і DROPPED.
            var current = new TemplateBuilder { TemplateVersionId = CurrentVersion, NextId = 2000 };
            var keepCurrent = current.Sheet("KEEP");
            var currentSnapshot = current.Build();

            var old = new TemplateBuilder { TemplateVersionId = OldVersion, NextId = 1000 };
            var keepOld = old.Sheet("KEEP");
            var droppedOld = old.Sheet("DROPPED");
            var oldSnapshot = old.Build();

            // Менеджер проєкту (Manage): бачить документ, видає й переглядає передачі.
            var builder = new AccessBuilder { UserId = Caller }
                .Permission("Document.View")
                .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Manage);
            if (DenyKeepInCurrent)
            {
                builder.Deny(ResourceKind.Sheet, keepCurrent.Id);
            }

            if (DenyKeepInOld)
            {
                builder.Deny(ResourceKind.Sheet, keepOld.Id);
            }

            if (DenyDroppedInOld)
            {
                builder.Deny(ResourceKind.Sheet, droppedOld.Id);
            }

            var access = Substitute.For<IAccessDecisionService>();
            access.BuildProfileAsync(Caller, Arg.Any<CancellationToken>()).Returns(builder.Build());
            var all = SingleVersion
                ? currentSnapshot
                : currentSnapshot with
                {
                    Sheets = [.. currentSnapshot.Sheets, .. oldSnapshot.Sheets],
                    VersionsByMonth = [new TimelineEntry(209901, OldVersion), new TimelineEntry(209903, CurrentVersion)],
                };
            access.ReadScopeAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
                .Returns(call => DocumentReadScope.For(call.Arg<AccessProfile>(), AccessBuilder.ProjectId, all, Caller));

            var store = Substitute.For<IEditAssignmentManagementStore>();
            store.FindDocumentAsync(Document, Arg.Any<CancellationToken>())
                .Returns(new EditAssignmentDocumentRef(Document, AccessBuilder.ProjectId, "DOC-900", Caller, ProjectStatus.Active, false));
            store.GetUsersAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<int, EditAssignmentUserRef>());

            List<EditAssignment> given = Months.Length > 0
                ? [.. Months.Select(m => Assignment("KEEP", m))]
                : [Assignment("KEEP"), Assignment("DROPPED"), Assignment("GONE"), Assignment(null)];
            var assignments = Substitute.For<IEditAssignmentStore>();
            assignments.ListByDocumentAsync(Document, Arg.Any<CancellationToken>())
                .Returns(given);

            var documents = Substitute.For<IDocumentStore>();
            documents.GetTemplateVersionIdAsync(Document, Arg.Any<CancellationToken>()).Returns(CurrentVersion);
            documents.FindTemplateIdAsync(Document, Arg.Any<CancellationToken>()).Returns((int?)TemplateId);

            var metadata = Substitute.For<IMetadataCache>();
            metadata.GetAsync(CurrentVersion, Arg.Any<CancellationToken>()).Returns(currentSnapshot);
            metadata.GetAsync(OldVersion, Arg.Any<CancellationToken>()).Returns(oldSnapshot);

            var timeline = Substitute.For<IProjectVersionTimeline>();
            timeline.GetAsync(AccessBuilder.ProjectId, (int?)TemplateId, Arg.Any<CancellationToken>())
                .Returns(SingleVersion
                    ? []
                    : (IReadOnlyList<TimelineEntry>)[new TimelineEntry(209901, OldVersion), new TimelineEntry(209903, CurrentVersion)]);

            var user = Substitute.For<ICurrentUser>();
            user.UserId.Returns(Caller);

            return new ListEditAssignmentsHandler(
                assignments, store, access, documents, metadata, user, new TestClock(Now), timeline);
        }

        private static EditAssignment Assignment(string? sheetCode, int? month = null)
        {
            var assignment = new EditAssignment(
                Document,
                EditAssignmentSlice.Create(sheetCode, tableCode: null, monthNumber: null, periodKey: month),
                isExclusive: false,
                delegatedByUserId: Caller,
                handoffId: Guid.NewGuid(),
                createdByUserId: Caller,
                utcNow: Now,
                level: GrantLevel.Read);
            assignment.AddRecipient(77, Caller, Now);
            return assignment;
        }
    }
}
