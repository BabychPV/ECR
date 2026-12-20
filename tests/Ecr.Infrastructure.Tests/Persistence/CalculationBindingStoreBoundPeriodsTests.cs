// tests/Ecr.Infrastructure.Tests/Persistence/CalculationBindingStoreBoundPeriodsTests.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// Template batch AC-3: candidates of the range recalculation after a methodology publish — document periods whose tables
/// are bound to the methodology, with the period end inside [from, before). One set-based query.
/// </summary>
/// <remarks>
/// Mutations: drop the <c>endBefore</c> filter — the first test sees 202605..202606 (red); drop the binding filter — the
/// unbound methodology returns periods (red).
/// </remarks>
[Collection("SqlServer")]
public sealed class CalculationBindingStoreBoundPeriodsTests(SqlServerFixture sql)
{
    private readonly TestDocumentBuilder _builder = new(sql.ConnectionString);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-NEW-template-batch-AC3")]
    public async Task Лише_періоди_зв_язаних_документів_у_межах_діапазону()
    {
        var doc = await _builder.BuildAsync(columnCount: 2, rowCount: 1, periodKey: 202601);
        for (var month = 2; month <= 6; month++)
        {
            await _builder.AddPeriodInstanceAsync(doc, new PeriodKey(202600 + month));
        }

        int bound, unbound;
        await using (var db = _builder.CreateContext())
        {
            var first = NewMethodology("BP");
            var second = NewMethodology("BQ");
            db.Methodologies.AddRange(first, second);
            await db.SaveChangesAsync();
            db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, doc.ColumnDefIds[1], first.Id, "Y", "{}"));
            await db.SaveChangesAsync();
            (bound, unbound) = (first.Id, second.Id);
        }

        await using var read = _builder.CreateContext();
        var store = new CalculationBindingStore(read);

        var inRange = await store.ListBoundDocumentPeriodsAsync(bound, new DateOnly(2026, 3, 1), new DateOnly(2026, 5, 1), CancellationToken.None);
        var open = await store.ListBoundDocumentPeriodsAsync(bound, new DateOnly(2026, 5, 1), null, CancellationToken.None);
        var none = await store.ListBoundDocumentPeriodsAsync(unbound, new DateOnly(2026, 1, 1), null, CancellationToken.None);

        Assert.Equal([202603, 202604], inRange.Where(p => p.DocumentId == doc.DocumentId).Select(p => p.PeriodKey));
        Assert.Equal(new DateOnly(2026, 4, 30), inRange.Single(p => p.PeriodKey == 202604).PeriodEnd);
        Assert.Equal([202605, 202606], open.Where(p => p.DocumentId == doc.DocumentId).Select(p => p.PeriodKey));
        Assert.Empty(none);
    }

    private static Methodology NewMethodology(string prefix)
        => new(EcrCode.Create($"{prefix}_{Guid.NewGuid():N}"[..12]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Bound periods" }));
}
