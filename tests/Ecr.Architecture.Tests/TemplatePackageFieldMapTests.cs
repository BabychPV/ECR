// tests/Ecr.Architecture.Tests/TemplatePackageFieldMapTests.cs
using Ecr.Application.Templates.Package;
using Ecr.Domain.Entities.Configuration;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// Пакет шаблону (<c>ecr-template-package</c>) не губить полів мовчки: кожна збережувана властивість кожної сутності
/// шаблону має рішення в <see cref="TemplatePackageFieldMap"/> — переноситься або ні з причиною.
/// </summary>
/// <remarks>
/// ⛔ Властивості беруться з МОДЕЛІ EF (те, що справді лежить у базі, зокрема тіньові), а не з переліку, переписаного
/// руками: поле, додане сутності завтра, робить сторож червоним, доки хтось не вирішить, чи їде воно в пакет.
/// Мутаційний доказ (локально): прибрати <c>"Precision"</c> з рішення <c>ColumnDef</c> — сторож червоний, називаючи
/// <c>ColumnDef.Precision</c>; дописати неіснуюче ім'я — червоний другий тест.
/// </remarks>
public sealed class TemplatePackageFieldMapTests
{
    /// <summary>Сутності, що складають шаблон у пакеті (DESIGN-TEMPLATE-PACKAGE-2026-12-02 §3).</summary>
    private static readonly Type[] Exported =
    [
        typeof(Template), typeof(TemplateVersion), typeof(SheetDef), typeof(TableDef), typeof(ColumnDef),
        typeof(RowDef), typeof(ColumnHeaderGroupDef), typeof(FormulaDef), typeof(ValidationRule), typeof(StyleDef),
        typeof(ConditionalFormatRule), typeof(HeaderFieldDef), typeof(TableRelationDef), typeof(MonthInputAlias),
        typeof(SheetGroupRule),
    ];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Кожна_збережувана_властивість_сутності_шаблону_має_рішення_для_пакета()
    {
        using var db = Context();

        var undecided = new List<string>();
        foreach (var type in Exported)
        {
            Assert.True(
                TemplatePackageFieldMap.Entities.TryGetValue(type, out var decision),
                $"{type.Name}: немає рішення в TemplatePackageFieldMap.");

            foreach (var name in Persisted(db, type))
            {
                if (!decision.Exported.Contains(name) && !decision.NotExported.ContainsKey(name))
                {
                    undecided.Add($"{type.Name}.{name}");
                }
            }
        }

        Assert.True(
            undecided.Count == 0,
            "Збережувані властивості без рішення «у пакет / не в пакет» (TemplatePackageFieldMap):"
            + Environment.NewLine + string.Join(Environment.NewLine, undecided));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Мапа_пакета_не_називає_неіснуючих_властивостей_і_не_суперечить_собі()
    {
        using var db = Context();

        var problems = new List<string>();
        foreach (var (type, decision) in TemplatePackageFieldMap.Entities)
        {
            var persisted = Persisted(db, type).ToHashSet(StringComparer.Ordinal);
            problems.AddRange(decision.Exported.Concat(decision.NotExported.Keys)
                .Where(name => !persisted.Contains(name))
                .Select(name => $"{type.Name}.{name}: у моделі EF такої властивості немає"));
            problems.AddRange(decision.Exported
                .Where(decision.NotExported.ContainsKey)
                .Select(name => $"{type.Name}.{name}: і в пакеті, і поза ним"));
            problems.AddRange(decision.NotExported
                .Where(p => string.IsNullOrWhiteSpace(p.Value))
                .Select(p => $"{type.Name}.{p.Key}: без причини"));
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    private static IEnumerable<string> Persisted(EcrDbContext db, Type type)
    {
        var entity = db.Model.FindEntityType(type);
        Assert.NotNull(entity);

        return entity.GetProperties().Select(p => p.Name)
            .Concat(entity.GetComplexProperties().Select(p => p.Name))
            .Distinct(StringComparer.Ordinal);
    }

    private static EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer("Server=(guard-does-not-connect);Database=Ecr;Trusted_Connection=True")
            .Options);
}
