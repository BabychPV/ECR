// tests/Ecr.Infrastructure.Tests/Persistence/SourceDeletionPlanTests.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.External;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Persistence.Deletion;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// integ-source-delete-cascade (DESIGN §4, сторож): план стирання виводиться з моделі EF — КОЖЕН FK на
/// <c>ext.DataSource</c>, <c>ext.SourceEntity</c>, <c>calc.CalcSubject</c> (і далі вглиб) має крок; нова таблиця з FK на них
/// потрапляє в перегляд наслідків і в стирання без правки коду. Без бази.
/// </summary>
/// <remarks>Мутація: у побудові плану пропустити залежних одного рівня — червоніє перше твердження.</remarks>
public sealed class SourceDeletionPlanTests
{
    private static readonly Type[] Roots = [typeof(DataSource), typeof(SourceEntity), typeof(CalcSubject)];

    [Fact]
    [Trait("Requirement", "SRC-DEL-AC-U")]
    public void Кожна_таблиця_з_FK_на_обʼєкти_кошика_і_глибше_має_крок_стирання()
    {
        using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer("Server=.;Database=none").Options);
        var plan = SourceDeletionPlan.Build(db.Model);
        var covered = plan.Steps.Select(s => s.Table).ToHashSet(StringComparer.Ordinal);

        var expected = new HashSet<string>(StringComparer.Ordinal);
        var frontier = new Queue<Microsoft.EntityFrameworkCore.Metadata.IEntityType>(
            Roots.Select(t => db.Model.FindEntityType(t)!));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (frontier.Count > 0)
        {
            var principal = frontier.Dequeue();
            if (!seen.Add(principal.Name))
            {
                continue;
            }

            foreach (var fk in principal.GetReferencingForeignKeys())
            {
                var dependent = fk.DeclaringEntityType;
                if (Roots.Contains(dependent.ClrType) || dependent == principal || dependent.GetTableName() is null)
                {
                    continue;
                }

                expected.Add($"{dependent.GetSchema()}.{dependent.GetTableName()}");
                frontier.Enqueue(dependent);
            }
        }

        Assert.NotEmpty(expected);
        Assert.Empty(expected.Except(covered));

        // Знані сьогодні — щоб сторож не став порожнім через зміну моделі.
        Assert.Contains("ext.RawDataPoint", covered);
        Assert.Contains("calc.CalculationResult", covered);
        Assert.Contains("itg.CollectionCoverage", covered);
        Assert.Contains("ext.SourceEventFieldMap", covered);

        // Логічні залежні за ім'ям колонки (без FK): зовнішні ключі довідника за з'єднанням.
        Assert.Contains("dic.RegistryExternalKey", covered);

        // Самопосилання (розклад, що залежить від розкладу сутності) — відчіплюється, а не стирається.
        Assert.Contains(plan.Steps, s => s.Table == "ext.CollectionSchedule" && s.SetNullColumn == "DependsOnScheduleId");

        // Залежні стираються раніше за батьків.
        Assert.True(
            plan.Steps.ToList().FindIndex(s => s.Table == "itg.CollectionCoverage")
            < plan.Steps.ToList().FindIndex(s => s.Table == "itg.CollectionRun"));
        Assert.True(
            plan.Steps.ToList().FindIndex(s => s.Table == "calc.CalculationResult")
            < plan.Steps.ToList().FindLastIndex(s => s.Table == "calc.CalculationRun"));
    }
}
