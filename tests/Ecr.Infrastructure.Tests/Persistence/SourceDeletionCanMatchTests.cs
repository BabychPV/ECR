// tests/Ecr.Infrastructure.Tests/Persistence/SourceDeletionCanMatchTests.cs
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Persistence.Deletion;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-delayed-job-overflow (тестер b85, MED: перегляд наслідків порожнього з'єднання — 6,4 с): крок плану, усі масиви
/// якого (<c>@d</c>, <c>@e</c>, <c>@s</c>) порожні, не запитується — ні в лічильниках, ні в дотиках документів. Пропуск
/// чесний лише тому, що кожна умова плану згадує хоч один масив і не має заперечень: це тест і тримає.
/// </summary>
/// <remarks>Мутації — в описі коміту.</remarks>
public sealed class SourceDeletionCanMatchTests
{
    private static SourceDeletionPlan Plan()
    {
        // Модель EF будується без з'єднання — база не потрібна.
        using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer("Server=unused;Database=unused;Integrated Security=true;TrustServerCertificate=True").Options);
        return SourceDeletionStore.PlanFor(db);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Кожна_умова_плану_згадує_масив_і_не_має_заперечень()
    {
        var steps = Plan().Deletes;

        Assert.NotEmpty(steps);
        Assert.All(steps, s =>
        {
            Assert.True(
                s.Predicate.Contains("@d", StringComparison.Ordinal) || s.Predicate.Contains("@e", StringComparison.Ordinal)
                || s.Predicate.Contains("@s", StringComparison.Ordinal),
                $"{s.Table}: умова без @d/@e/@s — {s.Predicate}");
            Assert.DoesNotContain(" NOT ", s.Predicate.ToUpperInvariant(), StringComparison.Ordinal);
        });
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Порожнє_зєднання_рахує_лише_кроки_під_d_а_порожній_обсяг_жодного()
    {
        var steps = Plan().Deletes;
        var empty = new SourceDeletionStore.PurgeParameters([], [], []);
        var connectionOnly = new SourceDeletionStore.PurgeParameters([4], [], []);
        var withStream = new SourceDeletionStore.PurgeParameters([4], [], [9]);

        Assert.DoesNotContain(steps, s => empty.CanMatch(s.Predicate));

        var counted = steps.Where(s => connectionOnly.CanMatch(s.Predicate)).ToList();
        Assert.NotEmpty(counted);
        Assert.All(counted, s => Assert.Contains("@d", s.Predicate, StringComparison.Ordinal));
        Assert.True(counted.Count < steps.Count(), "порожнє з'єднання мало б пропустити кроки лише під @e/@s");

        Assert.Contains(steps, s => !s.Predicate.Contains("@d", StringComparison.Ordinal) && withStream.CanMatch(s.Predicate));
    }
}
