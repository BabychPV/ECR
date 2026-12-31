using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>Places outside formulas that take a field: a published report data set and a binding of a permit table.</summary>
public sealed partial class RegistryFieldRetirementSqlTests
{
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData("Area", true)]
    [InlineData("Name", false)]
    public async Task A_published_report_data_set_that_takes_the_field_is_named_and_does_not_refuse(string column, bool named)
    {
        var registry = await SeedRegistryAsync(entries: 0);
        var code = "RFD_" + Guid.NewGuid().ToString("N")[..8];
        await using (var db = Context())
        {
            var dataset = new ReportDataset(code, Text("Data set"));
            db.Add(dataset);
            await db.SaveChangesAsync();
            var revision = new ReportDatasetRevision(dataset.Id, 1);
            db.Add(revision);
            await db.SaveChangesAsync();
            var target = new ReportDatasetColumn(revision.Id, 1, "C1", ReportDatasetColumnKind.Text, Text("C1"), null);
            var source = new ReportDatasetSource(revision.Id, 1, "T", "S", "B", ReportDatasetSourceShape.Wide, null, null);
            source.SetJoins(
                $$"""[{"alias":"r","kind":2,"target":{"registry":"{{registry.Code}}"},"keys":[{"source":"Pick","target":"Code"}]}]""");
            db.Add(target);
            db.Add(source);
            await db.SaveChangesAsync();
            db.Add(new ReportDatasetMap(
                revision.Id, source, target, ReportDatasetMapKind.Column, $$"""{"column":"{{column}}","join":"r"}"""));
            await db.SaveChangesAsync();
            revision.Publish(userId: 1, "Test", Now);   // FK to sec.User: the seeded administrator
            await db.SaveChangesAsync();
        }

        await using var read = Context();
        var usage = await Retirement(read).UsageAsync(registry.Code, "Area", CancellationToken.None);

        Assert.Empty(usage.Refusals);
        Assert.Equal(named, usage.Uses.Any(u => u.Label == code));
    }

    /// <summary>A permit type and its table keep their fields in registries too, so a data set that starts from or joins one of them takes them there.</summary>
    /// <remarks>Mutation: only the joins of a registry by its own code are looked at, as before - the cases that are named are red.</remarks>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData("base", "Area", null, true)]
    [InlineData("base", "Area_Name_en", null, true)]
    [InlineData("base", "Name", "Area", true)]
    [InlineData("base", "Name", null, false)]
    [InlineData("otherBase", "Area", "Area", false)]
    [InlineData("header", "Area", null, true)]
    [InlineData("table", "Area", null, true)]
    [InlineData("otherTable", "Area", null, false)]
    public async Task A_published_report_data_set_that_takes_the_field_from_a_permit_is_named(string from, string column, string? filter, bool named)
    {
        var registry = await SeedRegistryAsync(entries: 0);
        var (elsewhere, other) = (await SeedRegistryAsync(entries: 0), await SeedRegistryAsync(entries: 0));
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var code = "RFD_" + tag;
        await using (var db = Context())
        {
            var isHeader = from is "base" or "header";
            var type = new PermitTypeDef(EcrCode.Create("RFP_" + tag), Text("permit"), PermitCategory.Air, isHeader ? registry.Id : elsewhere.Id);
            db.PermitTypeDefs.Add(type);
            var dataset = new ReportDataset(code, Text("Data set"));
            db.Add(dataset);
            await db.SaveChangesAsync();
            db.PermitTypeTables.Add(new PermitTypeTable(type.Id, EcrCode.Create("Limits"), Text("Limits"), 1, isHeader ? elsewhere.Id : registry.Id));
            db.PermitTypeTables.Add(new PermitTypeTable(type.Id, EcrCode.Create("Other"), Text("Other"), 2, other.Id));
            var revision = new ReportDatasetRevision(dataset.Id, 1);
            db.Add(revision);
            await db.SaveChangesAsync();
            var target = new ReportDatasetColumn(revision.Id, 1, "C1", ReportDatasetColumnKind.Text, Text("C1"), null);
            var isBase = from is "base" or "otherBase";
            var source = isBase
                ? ReportDatasetSource.ForBase(revision.Id, 1, ReportDatasetSourceShape.Permit, $$"""{"permitType":"RFP_{{tag}}","drafts":0,"notInForce":1}""", null, null)
                : new ReportDatasetSource(revision.Id, 1, "T", "S", "B", ReportDatasetSourceShape.Wide, null, null);
            source.SetOptions(null, null, filter is null ? null : $$"""[{"column":"{{filter}}","op":"notEmpty"}]""", null);
            if (!isBase)
            {
                var (kind, table) = from == "header" ? (0, string.Empty) : (1, $$""","table":"{{(from == "table" ? "Limits" : "Other")}}" """);
                source.SetJoins(
                    $$"""[{"alias":"r","kind":{{kind}},"target":{"permitType":"RFP_{{tag}}"{{table}}},"keys":[{"source":"Pick","target":"_EntryCode"}]}]""");
            }

            db.Add(target);
            db.Add(source);
            await db.SaveChangesAsync();
            db.Add(new ReportDatasetMap(
                revision.Id, source, target, ReportDatasetMapKind.Column, isBase ? $$"""{"column":"{{column}}"}""" : $$"""{"column":"{{column}}","join":"r"}"""));
            await db.SaveChangesAsync();
            revision.Publish(userId: 1, "Test", Now);
            await db.SaveChangesAsync();
        }

        await using var read = Context();
        var usage = await Retirement(read).UsageAsync(registry.Code, "Area", CancellationToken.None);

        Assert.Equal(named, usage.Uses.Any(u => u.Label == code));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_publication_whose_permit_binding_reads_a_retired_field_is_refused()
    {
        var registry = await SeedRegistryAsync(entries: 0);
        await using (var db = Context())
        {
            await Retirement(db).RetireAsync(
                registry.Code, "Area", "no longer collected", $"\"{registry.DefinitionVersion}\"", CancellationToken.None);
        }

        var versionId = await SeedDraftAsync(registry, "REGFIELD([Pick], 'Name')");
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using (var db = Context())
        {
            var type = new PermitTypeDef(EcrCode.Create("RFP_" + tag), Text("permit"), PermitCategory.Air, registry.Id);
            db.PermitTypeDefs.Add(type);
            await db.SaveChangesAsync();
            var permitTable = new PermitTypeTable(type.Id, EcrCode.Create("Limits"), Text("Limits"), 1, registry.Id);
            db.PermitTypeTables.Add(permitTable);
            await db.SaveChangesAsync();
            var column = await db.ColumnDefs.AsNoTracking()
                .Where(c => db.TableDefs.Any(t => t.Id == c.TableDefId
                                                  && db.SheetDefs.Any(s => s.Id == t.SheetDefId && s.TemplateVersionId == versionId))
                            && c.DataType == CellDataType.Decimal)
                .SingleAsync();
            var binding = new PermitSheetBinding(
                EcrCode.Create("B" + tag), versionId, column.TableDefId, type.Id, permitTable.Id,
                PermitBindingMode.Rows, PermitSelectionRule.ByFacilityPeriodEnd, headerFieldDefId: null);
            binding.AddColumn(new PermitSheetBindingColumn(PermitColumnRole.Limit, EcrCode.Create("Area"), column.Id, 0));
            db.PermitSheetBindings.Add(binding);
            await db.SaveChangesAsync();
        }

        var refused = await Assert.ThrowsAsync<BusinessRuleException>(
            () => PublishAsync(versionId, Substitute.For<IAuditWriter>()));

        Assert.Equal("err.ECR-REG-0422.publishReadsRetired", refused.Details!["messageKey"]);
    }
}
