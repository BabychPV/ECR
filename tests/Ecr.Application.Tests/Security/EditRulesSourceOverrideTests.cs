using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Security;

/// <summary>
/// ✎ D-603 (крок 5): комірка, прив'язана до PI (<see cref="CellAccessContext.CellIsSourced"/>), для людини — та сама гілка,
/// що й комірка формули (D-461): писати можна лише як ручне значення, коли прив'язка дозволяє (чи комірка вже ручна,
/// <see cref="CellAccessContext.FormulaOverridable"/>) І є право <see cref="EditRules.OverrideFormulaPermission"/>.
/// Технічного автора інтеграції ознака не зачіпає.
/// </summary>
/// <remarks>
/// Мутації (локально, не комітяться): у <c>EditRules.CanEdit</c> не включати <c>CellIsSourced</c> у гілку формули —
/// червоніють «без права — CalculatedCell» і «прив'язка не дозволяє»; не виключати <c>IsIntegrationWriter</c> —
/// червоніє «інтеграцію не зачіпає»; не ставити <c>ViaSourceOverride</c> — червоніє позначка рішення.
/// </remarks>
public sealed class EditRulesSourceOverrideTests
{
    private static AccessProfile Writer(params string[] permissions)
    {
        var builder = new AccessBuilder().Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Write);
        foreach (var permission in permissions)
        {
            builder = builder.Permission(permission);
        }

        return builder.Build();
    }

    private static CellAccessContext SourcedCell(bool overridable)
        => AccessBuilder.Cell() with { CellIsSourced = true, FormulaOverridable = overridable };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "D-603")]
    public void Прив_язка_дозволяє_і_є_право_запис_як_ручне_значення_замість_PI()
    {
        var decision = EditRules.CanEdit(Writer(EditRules.OverrideFormulaPermission), SourcedCell(true));

        Assert.True(decision.IsAllowed);
        Assert.True(decision.ViaFormulaOverride);
        Assert.True(decision.ViaSourceOverride);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "D-603")]
    public void Без_права_лише_запис_у_аркуш_значення_PI_не_замінює()
    {
        var decision = EditRules.CanEdit(Writer(), SourcedCell(true));

        Assert.False(decision.IsAllowed);
        Assert.Equal(EditDenyReason.CalculatedCell, decision.Reason);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "D-603")]
    public void Прив_язка_не_дозволяє_право_не_допомагає()
    {
        var decision = EditRules.CanEdit(Writer(EditRules.OverrideFormulaPermission), SourcedCell(false));

        Assert.Equal(EditDenyReason.CalculatedCell, decision.Reason);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "D-603")]
    public void Інтеграцію_ознака_прив_язки_не_зачіпає()
    {
        var own = Writer();
        var integration = new AccessProfile
        {
            OwnerScopedProjectIds = new HashSet<int>(),
            CacheKey = own.CacheKey + "|integration-job",
            UserId = own.UserId,
            SecurityStamp = own.SecurityStamp,
            Permissions = own.Permissions,
            Grants = own.Grants,
            Denies = own.Denies,
            RoleIds = own.RoleIds,
            IsIntegrationWriter = true,
        };

        foreach (var overridable in new[] { true, false })
        {
            var decision = EditRules.CanEdit(integration, SourcedCell(overridable));

            Assert.True(decision.IsAllowed, decision.Reason.ToString());
            Assert.False(decision.ViaFormulaOverride);
            Assert.False(decision.ViaSourceOverride);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "D-603")]
    public void Формула_не_позначається_як_PI_а_звичайна_комірка_взагалі_не_ручна()
    {
        var right = Writer(EditRules.OverrideFormulaPermission);

        var formula = EditRules.CanEdit(
            right, AccessBuilder.Cell() with { ColumnIsComputed = true, FormulaOverridable = true });
        Assert.True(formula.ViaFormulaOverride);
        Assert.False(formula.ViaSourceOverride);

        var plain = EditRules.CanEdit(right, AccessBuilder.Cell());
        Assert.True(plain.IsAllowed);
        Assert.False(plain.ViaFormulaOverride);
        Assert.False(plain.ViaSourceOverride);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "D-603")]
    public void Решта_правил_перемагає_симуляція_період_подано_рядок_грант()
    {
        var right = EditRules.OverrideFormulaPermission;

        var simulation = new AccessBuilder().Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Write)
            .Permission(right).Build(simulation: true, simulatedFor: 7);
        Assert.Equal(EditDenyReason.SimulationReadOnly, EditRules.CanEdit(simulation, SourcedCell(true)).Reason);

        var closed = AccessBuilder.Cell(period: PeriodState.Closed) with { CellIsSourced = true, FormulaOverridable = true };
        Assert.Equal(EditDenyReason.PeriodClosed, EditRules.CanEdit(Writer(right), closed).Reason);

        var submitted = AccessBuilder.Cell(sheet: DocumentStatus.Submitted) with { CellIsSourced = true, FormulaOverridable = true };
        Assert.Equal(EditDenyReason.DocumentSubmitted, EditRules.CanEdit(Writer(right), submitted).Reason);

        Assert.Equal(
            EditDenyReason.RowReadOnly,
            EditRules.CanEdit(Writer(right), SourcedCell(true) with { RowIsReadOnly = true }).Reason);

        var reader = new AccessBuilder().Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read)
            .Permission(right).Build();
        Assert.Equal(EditDenyReason.InsufficientGrantLevel, EditRules.CanEdit(reader, SourcedCell(true)).Reason);
    }
}
