using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Errors;
using Ecr.Application.Permits.Dto;
using Ecr.Application.Registries;
using Ecr.Application.Registries.Retirement;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// A column of a sheet takes a field of a permit table through a binding: that field cannot be retired, or a renewed permit
/// would put an empty limit on the sheet. Invented codes.
/// </summary>
[Collection("SqlServer")]
public sealed class PermitBindingRetiredFieldTests(SqlServerFixture sql)
{
    private readonly string _tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();

    private string TypeCode => $"RB{_tag}";

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_field_that_a_binding_puts_on_a_sheet_is_not_retired_and_a_renewed_permit_keeps_its_limit()
    {
        await using var h = await PermitHarness.CreateAsync(
            sql,
            [
                .. PermitHarness.EverythingWithData, SaveRegistryDefinitionHandler.Permission,
                PublishRegistryDefinitionHandler.Permission,
            ]);
        await PermitFixtures.PublishTypeAsync(h, TypeCode);
        var table = await PermitFixtures.TableDefAsync(h, TypeCode, "Limits");
        var binding = await BindAsync(h, table.Id, "Annual");

        await using var create = await h.NextRequestAsync();
        var permit = await create.CreatePermit.HandleAsync(
            new CreatePermitRequest(TypeCode, "RB-1", null, null, new DateOnly(2026, 1, 1), new DateOnly(2027, 1, 1), null), default);
        await PermitFixtures.AddRowAsync(h, TypeCode, "Limits", permit.Id, "A", 10m);
        await using var activate = await h.NextRequestAsync();
        await activate.ActivatePermit.HandleAsync(permit.Id, default);

        await using var retire = await h.NextRequestAsync();
        var definition = await PermitFixtures.TableDefAsync(retire, TypeCode, "Limits");
        var error = await Record.ExceptionAsync(
            () => Retirement(retire).RetireAsync(
                definition.Code, "Annual", "no longer collected", $"\"{definition.DefinitionVersion}\"",
                CancellationToken.None));

        // What the person would see on the sheet: the limit of the renewed permit.
        await using var renew = await h.NextRequestAsync();
        var renewed = await renew.RenewPermit.HandleAsync(permit.Id, null, default);
        Assert.Equal(10m, renewed.Tables.Single(t => t.Code == "Limits").Total);

        var refused = Assert.IsType<BusinessRuleException>(error);
        Assert.Equal("err.ECR-REG-0422.retireRead", refused.Details!["messageKey"]);
        var reader = (string)refused.Details["reader"]!;
        Assert.Contains(TypeCode, reader, StringComparison.Ordinal);
        Assert.Contains(binding, reader, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_permit_with_a_value_in_a_retired_header_field_is_renewed_without_it_and_the_screens_are_told()
    {
        await using var h = await PermitHarness.CreateAsync(
            sql,
            [
                .. PermitHarness.EverythingWithData, SaveRegistryDefinitionHandler.Permission,
                PublishRegistryDefinitionHandler.Permission,
            ]);
        await PermitFixtures.PublishTypeAsync(h, TypeCode);
        var header = (await h.Permits.FindByCodeAsync(TypeCode, default))!.HeaderRegistryDefId;
        await using (var db = sql.CreateContext())
        {
            db.RegistryFieldDefs.Add(new RegistryFieldDef(
                header, EcrCode.Create("Extra"), PermitHarness.Text("Extra"), CellDataType.String, 100));
            await db.SaveChangesAsync();
        }

        await using var create = await h.NextRequestAsync();
        var permit = await create.CreatePermit.HandleAsync(
            new CreatePermitRequest(
                TypeCode, "RH-1", null, null, new DateOnly(2026, 1, 1), new DateOnly(2027, 1, 1), null,
                new Dictionary<string, string?> { ["Extra"] = "kept in the old permit" }),
            default);
        await using var activate = await h.NextRequestAsync();
        await activate.ActivatePermit.HandleAsync(permit.Id, default);

        await using var retire = await h.NextRequestAsync();
        var definition = (await retire.Registries.FindDefinitionByIdAsync(header, default))!;
        await Retirement(retire).RetireAsync(
            definition.Code, "Extra", "no longer collected", $"\"{definition.DefinitionVersion}\"", CancellationToken.None);

        await using var renew = await h.NextRequestAsync();
        var renewed = await renew.RenewPermit.HandleAsync(permit.Id, null, default);
        Assert.Null(renewed.Fields.Single(f => f.Code == "Extra").Value);

        // The screens can only hide or lock a field they are told about.
        await using var read = await h.NextRequestAsync();
        var old = await read.GetPermit.HandleAsync(permit.Id, null, default);
        Assert.Equal("kept in the old permit", old.Fields.Single(f => f.Code == "Extra").Value);
        Assert.Contains(
            "\"IsRetired\":true", System.Text.Json.JsonSerializer.Serialize(old.Fields.Single(f => f.Code == "Extra")),
            StringComparison.Ordinal);
        await using var type = await h.NextRequestAsync();
        var shown = await type.Get.HandleAsync(TypeCode, default);
        Assert.Contains(
            "\"IsRetired\":true", System.Text.Json.JsonSerializer.Serialize(shown.HeaderFields.Single(f => f.Code == "Extra")),
            StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_retired_column_of_a_permit_table_is_told_to_the_screens()
    {
        await using var h = await PermitHarness.CreateAsync(
            sql,
            [
                .. PermitHarness.EverythingWithData, SaveRegistryDefinitionHandler.Permission,
                PublishRegistryDefinitionHandler.Permission,
            ]);
        await PermitFixtures.PublishTypeAsync(h, TypeCode);

        await using var retire = await h.NextRequestAsync();
        var limits = await PermitFixtures.TableDefAsync(retire, TypeCode, "Limits");
        await Retirement(retire).RetireAsync(
            limits.Code, "Note", "no longer collected", $"\"{limits.DefinitionVersion}\"", CancellationToken.None);

        await using var read = await h.NextRequestAsync();
        var table = (await read.Get.HandleAsync(TypeCode, default)).Tables.Single(t => t.Code == "Limits");

        // Read as text: the screens get the flag by this name.
        Assert.Contains(
            "\"IsRetired\":true", System.Text.Json.JsonSerializer.Serialize(table.Columns.Single(c => c.Code == "Note")),
            StringComparison.Ordinal);
    }

    /// <summary>A published template version whose sheet table takes the field through a binding; returns the column's place.</summary>
    private async Task<string> BindAsync(PermitHarness h, int tableRegistryDefId, string fieldCode)
    {
        await using var db = sql.CreateContext();
        var permitTable = await db.PermitTypeTables.AsNoTracking().SingleAsync(t => t.RegistryDefId == tableRegistryDefId);
        var now = h.Clock.UtcNow;
        var template = new Template(EcrCode.Create("RB" + _tag), PermitHarness.Text("Template"), 1, now);
        db.Templates.Add(template);
        await db.SaveChangesAsync();
        var version = new TemplateVersion(template.Id, "1.0.0.0", 1, now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();
        var sheet = new SheetDef(version.Id, EcrCode.Create("S" + _tag), PermitHarness.Text("Sheet"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(
            sheet.Id, EcrCode.Create("T" + _tag), PermitHarness.Text("Table"), 1, TableLayoutKind.PerPeriodInstance,
            TableRowMode.Dynamic);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var column = new ColumnDef(table.Id, EcrCode.Create("Cap"), PermitHarness.Text("Cap"), 1, CellDataType.Decimal);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync();
        var binding = new PermitSheetBinding(
            EcrCode.Create("B" + _tag), version.Id, table.Id, permitTable.PermitTypeDefId, permitTable.Id,
            PermitBindingMode.Rows, PermitSelectionRule.ByFacilityPeriodEnd, headerFieldDefId: null);
        binding.AddColumn(new PermitSheetBindingColumn(PermitColumnRole.Limit, EcrCode.Create(fieldCode), column.Id, 0));
        db.PermitSheetBindings.Add(binding);
        await db.SaveChangesAsync();
        await db.TemplateVersions.Where(v => v.Id == version.Id).ExecuteUpdateAsync(set => set
            .SetProperty(v => v.Status, TemplateVersionStatus.Published)
            .SetProperty(v => v.PublishedAt, (DateTime?)now)
            .SetProperty(v => v.PublishedByUserId, (int?)h.UserId));
        return $"S{_tag}.T{_tag}.Cap";
    }

    private static RegistryFieldRetirementHandler Retirement(PermitHarness h)
    {
        var methodologies = new MethodologyStore(h.Db, 1000);
        var store = new RegistryFieldReaderStore(h.Db);
        var readers = new RegistryFieldReaders(
            store, methodologies, new CalculationBindingStore(h.Db),
            new ScriptSourceCompiler(new MethodologyDraftStore(h.Db), methodologies), new RealFormulaEngine(),
            new Ecr.Application.Registries.Rules.RegistryRuleCompiler(new Ecr.Expressions.Parsing.Parser()), h.Clock);
        return new RegistryFieldRetirementHandler(
            h.Registries, h.Keys, store, readers, new RegistryBindingLock(h.Db), h.Uow,
            h.Audit, h.Access, h.User, h.Clock);
    }
}
