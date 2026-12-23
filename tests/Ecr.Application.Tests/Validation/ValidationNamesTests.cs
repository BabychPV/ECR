using Ecr.Application.Recalculation;
using Ecr.Application.Validation;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Validation;

/// <summary>fx-names-in-validation: a finding calls columns by their names in the language of whoever reads it.</summary>
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait("Requirement", "fx-names-in-validation")]
public sealed class ValidationNamesTests
{
    /// <summary>The check ran in English; the cell and the cell the error came from are read in Russian. Kazakh has no names here.</summary>
    [Theory]
    [InlineData("en", "Volume", "Fuel · Mass (R7)")]
    [InlineData("ru", "Объём", "Топливо · Масса (R7)")]
    [InlineData("kz", "Volume", "Fuel · Mass (R7)")]
    public void A_blocked_formula_names_both_cells_for_the_reader(string language, string column, string source)
    {
        var (snapshot, message) = Blocked();

        var read = ValidationMessageTemplates.Localize(
            message, language, catalog: null, ValidationColumnHeaders.Reader(snapshot, language)(message)).Message;

        Assert.StartsWith(column + ":", read, StringComparison.Ordinal);
        Assert.Contains(source, read, StringComparison.Ordinal);
    }

    /// <summary>The source is in a row added by a person: its service key is not shown, neither when made nor when read.</summary>
    [Theory]
    [InlineData("en", "Fuel · Mass (added by a user)")]
    [InlineData("ru", "Топливо · Масса (добавлена пользователем)")]
    public void The_service_key_of_the_source_row_is_not_shown(string language, string source)
    {
        const string rowKey = "0123456789abcdef0123456789abcdef";
        var (_, message) = Blocked(rowKey);

        var read = ValidationMessageTemplates.Localize(message, language, catalog: null).Message;

        Assert.Contains(source, read, StringComparison.Ordinal);
        Assert.DoesNotContain("((", read, StringComparison.Ordinal);
        Assert.DoesNotContain(rowKey, read, StringComparison.Ordinal);
        Assert.DoesNotContain(rowKey, message.Message, StringComparison.Ordinal);
    }

    /// <summary>A stored finding whose column is not in the version any more keeps the name it was stored with.</summary>
    [Fact]
    public void Without_the_column_in_the_version_the_stored_name_stays()
    {
        var (_, message) = Blocked();

        Assert.StartsWith("Volume:", ValidationMessageTemplates.Localize(message, "ru", catalog: null).Message, StringComparison.Ordinal);
    }

    /// <summary>The permit column of a finding at a month is not the column the finding stands at: that name must not replace it.</summary>
    [Fact]
    public void The_permit_column_is_not_replaced_by_the_month()
    {
        var parameters = Ecr.Application.Localization.MessageNames.Store(
            new Dictionary<string, string> { ["permit"] = "KZ1", ["month"] = "02.2026", ["days"] = "1-14" }, "column", Name("Permit", "Разрешение"));
        var message = new ValidationMessage(
            ValidationSeverity.Warning, "X", "stored", 1, "R1", "FEB", BlocksSave: false,
            MessageKey: ValidationMessageTemplates.PermitPartialMonth, Params: parameters);

        var read = ValidationMessageTemplates.Localize(message, "ru", catalog: null, columnName: "Февраль").Message;

        Assert.Contains("«Разрешение»", read, StringComparison.Ordinal);
        Assert.DoesNotContain("Февраль", read, StringComparison.Ordinal);
    }

    private static (TemplateVersionSnapshot Snapshot, ValidationMessage Message) Blocked(string sourceRow = "R7")
    {
        var template = new TemplateBuilder();
        var sheet = template.Sheet("S");
        var fuel = template.Table(sheet, "T_FUEL");
        fuel.Rename(Name("Fuel", "Топливо"));
        var mass = template.Column(fuel, "MASS");
        mass.Rename(Name("Mass", "Масса"));
        var table = template.Table(sheet, "T_MAIN");
        var volume = template.Column(table, "VOL");
        volume.Rename(Name("Volume", "Объём"));
        var snapshot = template.Build();

        var cell = new FormulaErrorCell(
            table.Id, SheetCopyId: null, "R1", volume.Id, FormulaError.BlockedKind, "#REF", SourcePeriodKey: null, fuel.Id, sourceRow, mass.Id);

        return (snapshot, Assert.Single(FormulaErrorIssues.Messages([cell], new Dictionary<int, TableDef> { [fuel.Id] = fuel, [table.Id] = table }, "en")));
    }

    private static LocalizedText Name(string en, string ru) => new(new Dictionary<string, string> { ["en"] = en, ["ru"] = ru });
}
