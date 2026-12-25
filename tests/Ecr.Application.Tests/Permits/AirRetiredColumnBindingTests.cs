using Ecr.Application.Permits.AirLimits;
using Ecr.Application.RegistryImport;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Permits;

/// <summary>
/// RF01: a saved import profile may name an added column by its code after the column is retired. The binding does not fail:
/// the field is reported as not saved and is not read; the column stays among the table's columns (the "will be empty" warning).
/// </summary>
public sealed class AirRetiredColumnBindingTests
{
    private static readonly string[] Fields = ["FILE_B", "FILE_C"];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public void A_field_named_by_the_code_of_a_retired_column_is_reported_and_not_read()
    {
        var sources = Table("SOURCES", "FILE_B");
        var substances = Table("SUBSTANCES", "FILE_C");
        var spec = BuiltInImportProfiles.EraTable33.WithFields(
            [
                .. BuiltInImportProfiles.EraTable33.Fields,
                new ImportFieldSpec { Name = "FILE_B", Level = ImportLevel.Parent, Column = "B" },
                new ImportFieldSpec { Name = "FILE_C", Level = ImportLevel.Child, Column = "C" },
            ],
            []);

        var binding = AirLimitsSchema.Bind(spec, sources, substances);

        Assert.Equal(Fields, binding.Unsaved.Intersect(Fields).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(binding.Spec.Fields, f => Fields.Contains(f.Name));
        Assert.DoesNotContain(binding.Read.Fields, f => Fields.Contains(f.Name));
        Assert.Contains("FILE_B", AirLimitsSchema.ParentColumnsOf(sources).Keys);
        Assert.Contains("FILE_C", AirLimitsSchema.ChildColumnsOf(substances).Keys);
    }

    private static RegistryDef Table(string code, string retiredColumn)
    {
        var table = new RegistryDef(EcrCode.Create(code), Text(code), isTemporal: false);
        var column = new RegistryFieldDef(table.Id, EcrCode.Create(retiredColumn), Text(retiredColumn), CellDataType.String, 1);
        column.Retire(1, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        table.AddField(column);
        return table;
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
