// tests/Ecr.Infrastructure.Tests/Persistence/MethodologyImplicitRegistryUseTests.MovedRole.cs
using Ecr.Application.Registries;
using Ecr.Application.Registries.Dto;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// integ-registry-field-roles: the substance code of a calculation comes from the field with the role. Moving the role changes the
/// numbers a calculation would give, so results calculated before it are out of date - through the same handler the registry
/// constructor calls.
/// </summary>
/// <remarks>Mutation proof: drop <c>BumpDataRevision</c> in <c>ApplyFieldRoles</c> - the results stay "up to date", red.</remarks>
public sealed partial class MethodologyImplicitRegistryUseTests
{
    [Fact]
    [Trait("Requirement", "integ-registry-field-roles")]
    public async Task Moved_substance_role_makes_results_out_of_date_and_a_renamed_field_does_not()
    {
        var registry = await RegistryAsync("R");
        await using (var db = Context())
        {
            (await db.RegistryFieldDefs.SingleAsync(f => f.RegistryDefId == registry.DefId)).MarkKey(true);
            db.RegistryFieldDefs.Add(new RegistryFieldDef(registry.DefId, EcrCode.Create("Other"), Text("Other"), CellDataType.String, 2));
            await db.SaveChangesAsync();
        }

        var version = await PublishAsync(UseKind.FormulaSubstances, registry, "1");
        var open = await MonthAsync(version, PeriodState.Open);
        var closed = await MonthAsync(version, PeriodState.Closed);

        await SaveDefinitionAsync(registry, label: "renamed", role: null);
        Assert.False(await StaleAsync(open));

        await SaveDefinitionAsync(registry, label: "renamed", role: "Other");
        Assert.True(await StaleAsync(open));
        Assert.True(await StaleAsync(closed));
    }

    /// <summary>Saves the definition as the constructor does; <paramref name="role"/> - code of the field that gets the role.</summary>
    private async Task SaveDefinitionAsync(Registry registry, string label, string? role)
    {
        await using var h = await PermitHarness.CreateAsync(sql, [SaveRegistryDefinitionHandler.Permission, "Registry.Publish"]);
        await using var db = Context();
        var uow = new UnitOfWork(db);
        var keys = new RegistryKeyStore(db);
        var handler = new SaveRegistryDefinitionHandler(
            new RegistryStore(db), uow, new AuditWriter(db), h.Access, h.User, new TestClock(DateTime.UtcNow), new UnitCatalog(db), keys,
            new Ecr.Application.Registries.Keys.RegistryKeyService(keys, uow));

        await using var read = Context();
        var current = await read.RegistryDefs.AsNoTracking().Include(d => d.Fields).SingleAsync(d => d.Id == registry.DefId);
        var fields = current.Fields.OrderBy(f => f.Ordinal).Select(f => new RegistryFieldSaveDto(
            f.Id, f.Code, Text(label), f.DataType.ToString(), f.Ordinal, f.IsRequired, f.IsKey, null, null,
            SystemRole: role is null ? null : f.Code == role ? RegistryFieldRoles.SubstanceCode : string.Empty)).ToList();
        await handler.HandleAsync(
            registry.Code, new SaveRegistryDefinitionDto(fields, [], "moved role in a test"), default,
            current.DefinitionVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
}
