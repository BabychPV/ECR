// tests/Ecr.Application.Tests/Documents/OwnerScopeMaskPeriodVersionTests.cs
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// ✎ B2 L4 (знахідка 2, A-2): маска колонок власника (<see cref="OwnerScopeMask"/>) будується за версією ПЕРІОДУ
/// перегляду, а не за чинною версією документа.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Безпека. Після переносу версії «з місяця X» період до X лишається на старій версії v1, а її колонки мають ІНШІ Id,
/// ніж у чинній v2. Вивантаження й порівняння старого періоду читають значення за Id колонок v1; маска за чинною версією
/// називала б Id колонок v2 — колонки чужих місяців лишались би поза маскою, тобто відкритими для ролі, що бачить лише
/// свій місяць.
/// </para>
/// <para>
/// Роутер — підміна з тими самими відповідями, що дає <c>MonthColumnRouter</c>: версія документа залежить від періоду
/// (старий — 11, новий — 22), чужими для місяця перегляду є всі місячні колонки, крім його власної; межі читання —
/// справжній <see cref="DocumentReadScope"/> з профілю, у якого заборонена колонка місяця, до якого немає доступу.
/// </para>
/// <para>
/// Мутаційний доказ: у <see cref="OwnerScopeMask.BlockedColumnIdsAsync"/> повернути виклик <c>GetDocumentAsync(documentId, ct)</c>
/// (без періоду) — червоніє <see cref="Старий_період_маскує_колонки_своєї_версії_а_не_чинної"/> (маска називає Id версії 22).
/// </para>
/// </remarks>
public sealed class OwnerScopeMaskPeriodVersionTests
{
    private const long Document = 700;
    private const int OldVersion = 11;
    private const int NewVersion = 22;
    private const int OldPeriod = 209902;   // до переносу «з 209903»
    private const int NewPeriod = 209903;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Старий_період_маскує_колонки_своєї_версії_а_не_чинної()
    {
        var world = new World();

        // Роль не має доступу до місяця 3 (колонки M3 обох версій заборонені), період перегляду — 209902 на версії 11.
        var blocked = await OwnerScopeMask.BlockedColumnIdsAsync(
            world.Router, world.Metadata, World.Scope(world.Old, denied: world.OldM3), Document, new PeriodKey(OldPeriod), CancellationToken.None);

        Assert.Equal(new[] { world.OldM3 }, blocked.Order());
        Assert.DoesNotContain(world.NewM3, blocked);
        await world.Router.DidNotReceive().GetDocumentAsync(Document, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Новий_період_маскує_колонки_чинної_версії()
    {
        var world = new World();

        var blocked = await OwnerScopeMask.BlockedColumnIdsAsync(
            world.Router, world.Metadata, World.Scope(world.New, denied: world.NewM1), Document, new PeriodKey(NewPeriod), CancellationToken.None);

        // Перегляд 209903: чужі M1, M2; заборонено M1 версії 22.
        Assert.Equal(new[] { world.NewM1 }, blocked.Order());
        Assert.DoesNotContain(world.OldM1, blocked);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Роль_з_доступом_до_усіх_місяців_нічого_не_маскує_у_старому_періоді()
    {
        var world = new World();

        var blocked = await OwnerScopeMask.BlockedColumnIdsAsync(
            world.Router, world.Metadata, World.Scope(world.Old, denied: null), Document, new PeriodKey(OldPeriod), CancellationToken.None);

        Assert.Empty(blocked);
    }

    /// <summary>Два знімки (версії 11 і 22): таблиця «місяці в колонках» з колонками M1..M3, різні Id, ті самі коди.</summary>
    private sealed class World
    {
        public World()
        {
            var old = Build(OldVersion, firstId: 1000, out var oldSnapshot);
            var current = Build(NewVersion, firstId: 2000, out var newSnapshot);
            Old = oldSnapshot;
            New = newSnapshot;
            OldM1 = old[0];
            OldM3 = old[2];
            NewM1 = current[0];
            NewM3 = current[2];

            Metadata = Substitute.For<IMetadataCache>();
            Metadata.GetAsync(OldVersion, Arg.Any<CancellationToken>()).Returns(oldSnapshot);
            Metadata.GetAsync(NewVersion, Arg.Any<CancellationToken>()).Returns(newSnapshot);

            Router.Enabled.Returns(true);
            Router.AppliesToTable(Arg.Any<TableDef>()).Returns(true);

            // Версія залежить від періоду: до X — 11, з X — 22; виклик без періоду віддає чинну (22).
            Router.GetDocumentAsync(Document, Arg.Is<PeriodKey>(p => p.Value < NewPeriod), Arg.Any<CancellationToken>())
                .Returns(new MonthRoutingDocument(Document, AccessBuilder.ProjectId, OldVersion));
            Router.GetDocumentAsync(Document, Arg.Is<PeriodKey>(p => p.Value >= NewPeriod), Arg.Any<CancellationToken>())
                .Returns(new MonthRoutingDocument(Document, AccessBuilder.ProjectId, NewVersion));
            Router.GetDocumentAsync(Document, Arg.Any<CancellationToken>())
                .Returns(new MonthRoutingDocument(Document, AccessBuilder.ProjectId, NewVersion));

            // Чужі для перегляду — місячні колонки інших місяців; власник — період свого місяця.
            Router.ForeignColumnsAsync(
                    Arg.Any<MonthRoutingDocument>(), Arg.Any<TableDef>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var table = call.Arg<TableDef>();
                    var view = call.Arg<PeriodKey>();
                    return (IReadOnlyList<ForeignColumn>)
                    [
                        .. table.Columns
                            .Where(c => c.IsMonthColumn && c.MonthNumber != view.Sequence)
                            .Select(c => new ForeignColumn(c, PeriodKey.Create(view.Year, c.MonthNumber!.Value))),
                    ];
                });
        }

        public IMonthColumnRouter Router { get; } = Substitute.For<IMonthColumnRouter>();

        public IMetadataCache Metadata { get; }

        public TemplateVersionSnapshot Old { get; }

        public TemplateVersionSnapshot New { get; }

        public int OldM1 { get; }

        public int OldM3 { get; }

        public int NewM1 { get; }

        public int NewM3 { get; }

        /// <summary>Межі читання ролі зі знімком <paramref name="snapshot"/>; колонка <paramref name="denied"/> заборонена.</summary>
        public static DocumentReadScope Scope(TemplateVersionSnapshot snapshot, int? denied)
        {
            var builder = new AccessBuilder { UserId = 9 }
                .Permission("Document.View")
                .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);
            if (denied is { } column)
            {
                builder.Deny(ResourceKind.Column, column);
            }

            return DocumentReadScope.For(builder.Build(), AccessBuilder.ProjectId, snapshot);
        }

        private static int[] Build(int versionId, int firstId, out TemplateVersionSnapshot snapshot)
        {
            var template = new TemplateBuilder { TemplateVersionId = versionId, NextId = firstId };
            var sheet = template.Sheet("S01");
            var table = template.Table(sheet, "T01", TableRowMode.Dynamic, TableLayoutKind.MonthsInColumns);
            var months = new[]
            {
                template.Column(table, "M1", CellDataType.Decimal, isMonthColumn: true).Id,
                template.Column(table, "M2", CellDataType.Decimal, isMonthColumn: true).Id,
                template.Column(table, "M3", CellDataType.Decimal, isMonthColumn: true).Id,
            };
            snapshot = template.Build();
            return months;
        }
    }
}
