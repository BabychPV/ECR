using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Domain.Tests.Configuration;

/// <summary>
/// ✎ no-hardcode-templates PR1: нові поля даних, що заміняють знання коду, — назва для розрахунків і запасні імена рядка,
/// політика видалення й системна роль довідника.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
public sealed class NoHardcodeFieldsTests
{
    [Fact]
    public void Запасні_імена_рядка_зберігаються_детермінованим_JSON_і_читаються_назад()
    {
        var row = new RowDef(1, RowKey.Create("F_C6_1_mass"), 1, new LocalizedText(), RowKind.Item);

        row.SetExportName("C6_1_mass");
        row.SetExportAliases(new Dictionary<string, int> { ["Z"] = 3, ["C6_C10_mass"] = 2 });

        Assert.Equal("C6_1_mass", row.ExportName);
        Assert.Equal("{\"C6_C10_mass\":2,\"Z\":3}", row.ExportAliasesJson);
        Assert.Equal(2, row.ExportAliases["C6_C10_mass"]);

        row.SetExportAliases(null);
        Assert.Null(row.ExportAliasesJson);
        Assert.Empty(row.ExportAliases);
    }

    /// <summary>✎ L-огляд #1206: запасні імена понад межу колонки — помилка домену ECR-TMPL-0422, значення не змінюється.</summary>
    /// <remarks>Мутація: прибрати перевірку довжини — червоне.</remarks>
    [Fact]
    public void Запасні_імена_довші_за_колонку_відмовляють_помилкою_домену()
    {
        var row = new RowDef(1, RowKey.Create("X"), 1, new LocalizedText(), RowKind.Item);
        row.SetExportAliases(new Dictionary<string, int> { ["A"] = 1 });
        var many = Enumerable.Range(0, 60).ToDictionary(i => $"Alias_{i:D2}_with_a_long_name", i => i);

        var error = Assert.Throws<Ecr.Domain.Abstractions.DomainException>(() => row.SetExportAliases(many));

        Assert.Equal("ECR-TMPL-0422", error.ErrorCode);
        Assert.Equal("{\"A\":1}", row.ExportAliasesJson);
        var fits = Enumerable.Range(0, 20).ToDictionary(i => $"N{i}", i => i);
        row.SetExportAliases(fits);
        Assert.True(row.ExportAliasesJson!.Length <= RowDef.MaxExportAliasesJsonLength);
    }

    [Fact]
    public void Назва_для_розрахунків_довша_за_колонку_відмовляє()
    {
        var row = new RowDef(1, RowKey.Create("X"), 1, new LocalizedText(), RowKind.Item);

        Assert.Throws<ArgumentOutOfRangeException>(() => row.SetExportName(new string('x', 129)));
        row.SetExportName(string.Empty);
        Assert.Equal(string.Empty, row.ExportName);
    }

    [Fact]
    public void Політика_видалення_і_роль_довідника_перевіряються()
    {
        var registry = new RegistryDef(EcrCode.Create("R1"), new LocalizedText(), isTemporal: false);
        Assert.Equal(RegistryDeletionPolicy.Normal, registry.DeletionPolicy);
        Assert.Null(registry.SystemRole);

        registry.ChangeDeletionPolicy(RegistryDeletionPolicy.Retired);
        registry.AssignSystemRole("gas.stream");

        Assert.Equal(RegistryDeletionPolicy.Retired, registry.DeletionPolicy);
        Assert.Equal("gas.stream", registry.SystemRole);
        Assert.Throws<ArgumentOutOfRangeException>(() => registry.ChangeDeletionPolicy((RegistryDeletionPolicy)9));
        Assert.Throws<ArgumentOutOfRangeException>(() => registry.AssignSystemRole(" "));
    }
}
