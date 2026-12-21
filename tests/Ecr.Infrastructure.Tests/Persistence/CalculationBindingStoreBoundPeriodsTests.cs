// tests/Ecr.Infrastructure.Tests/Persistence/CalculationBindingStoreBoundPeriodsTests.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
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

        await AddRunsAsync(doc, 202601, 202602, 202603, 202604, 202605, 202606);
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

    /// <summary>Review HIGH: a library reaches the documents through its importers, transitively (L2 ← L1 ← M → binding).</summary>
    /// <remarks>Mutation: walk no import hops — the library ids return nothing (red).</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-NEW-template-batch-AC3")]
    public async Task Бібліотека_через_імпортерів_транзитивно()
    {
        var doc = await _builder.BuildAsync(columnCount: 2, rowCount: 1, periodKey: 202601);
        await _builder.AddPeriodInstanceAsync(doc, new PeriodKey(202602));

        int deep, direct;
        await using (var db = _builder.CreateContext())
        {
            var l2 = NewMethodology("L2");
            var l1 = NewMethodology("L1");
            var main = NewMethodology("LM");
            l2.SetKind(MethodologyKind.Library);
            l1.SetKind(MethodologyKind.Library);
            db.Methodologies.AddRange(l2, l1, main);
            await db.SaveChangesAsync();

            var l1Version = new MethodologyVersion(l1.Id, "V1", CalculationLevel.Configuration, 1, DateTime.UtcNow);
            var mainVersion = new MethodologyVersion(main.Id, "V1", CalculationLevel.Configuration, 1, DateTime.UtcNow);
            db.MethodologyVersions.AddRange(l1Version, mainVersion);
            await db.SaveChangesAsync();

            db.MethodologyImports.Add(new MethodologyImport(l1Version.Id, l2.Id, l1.Id));
            db.MethodologyImports.Add(new MethodologyImport(mainVersion.Id, l1.Id, main.Id));
            db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, doc.ColumnDefIds[1], main.Id, "Y", "{}"));
            await db.SaveChangesAsync();
            (deep, direct) = (l2.Id, l1.Id);
        }

        await AddRunsAsync(doc, 202601, 202602);
        await using var read = _builder.CreateContext();
        var store = new CalculationBindingStore(read);

        foreach (var library in new[] { direct, deep })
        {
            var periods = await store.ListBoundDocumentPeriodsAsync(library, new DateOnly(2026, 1, 1), null, CancellationToken.None);
            Assert.Equal([202601, 202602], periods.Where(p => p.DocumentId == doc.DocumentId).Select(p => p.PeriodKey));
        }
    }

    /// <summary>
    /// Review MED (year layout): the bound table lives only on the year anchor (202601) while the document's other tables have
    /// monthly instances — the months of that year are candidates (month m's columns are computed by period m).
    /// </summary>
    /// <remarks>Mutation: candidates = only the bound table's own instance periods — 202603..202605 missing (red).</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Річна_таблиця_на_якорі_дає_місяці_року_документа()
    {
        var doc = await _builder.BuildAsync(columnCount: 2, rowCount: 1, periodKey: 202601);
        var other = await _builder.BuildAsync(columnCount: 2, rowCount: 1, periodKey: 202601);
        int methodologyId;
        await using (var db = _builder.CreateContext())
        {
            var methodology = NewMethodology("YA");
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();
            db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, doc.ColumnDefIds[1], methodology.Id, "Y", "{}"));
            await db.SaveChangesAsync();
            methodologyId = methodology.Id;
        }

        for (var month = 2; month <= 5; month++)
        {
            var key = new PeriodKey(202600 + month);
            await _builder.AddPeriodAsync(doc, key);
            await using var db = _builder.CreateContext();
            await db.Database.ExecuteSqlAsync($"""
                INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
                VALUES ({key.Value}, NEXT VALUE FOR doc.TableInstanceSeq, {doc.DocumentId}, {other.TableDefId}, SYSUTCDATETIME(), SYSUTCDATETIME())
                """);
        }

        await AddRunsAsync(doc, 202601, 202602, 202603, 202604, 202605);
        await using var read = _builder.CreateContext();
        var periods = await new CalculationBindingStore(read)
            .ListBoundDocumentPeriodsAsync(methodologyId, new DateOnly(2026, 3, 1), null, CancellationToken.None);

        Assert.Equal([202603, 202604, 202605], periods.Where(p => p.DocumentId == doc.DocumentId).Select(p => p.PeriodKey));
    }

    /// <summary>
    /// fx-main-e2e-after-pr5 AC-2: a publish refreshes results, so a bound period with NO calculation run (never calculated:
    /// nothing computed with the old version) is not a candidate. Before the fix the publish queued a year-wide cascade for a
    /// brand-new document: it ran a document that had never been pressed and held its submit behind ECR-SUB-4221.
    /// A run of the document or of its whole project (DocumentId null, D-557) counts — the same rule as calc-status.
    /// </summary>
    /// <remarks>
    /// AC-U: two template shapes — monthly instances of the bound table, and the year layout (bound table only on the
    /// anchor, another table of the template monthly) — each with its own methodology. Mutation: drop the run filter —
    /// 202601 (no run) is returned (red in both).
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Період_без_жодного_прогону_не_кандидат(bool yearLayout)
    {
        var doc = await _builder.BuildAsync(columnCount: 2, rowCount: 1, periodKey: 202601);
        var other = yearLayout ? await _builder.BuildAsync(columnCount: 2, rowCount: 1, periodKey: 202601) : null;
        foreach (var key in new[] { new PeriodKey(202602), new PeriodKey(202603) })
        {
            if (other is null)
            {
                await _builder.AddPeriodInstanceAsync(doc, key);
                continue;
            }

            await _builder.AddPeriodAsync(doc, key);
            await using var raw = _builder.CreateContext();
            await raw.Database.ExecuteSqlAsync($"""
                INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
                VALUES ({key.Value}, NEXT VALUE FOR doc.TableInstanceSeq, {doc.DocumentId}, {other.TableDefId}, SYSUTCDATETIME(), SYSUTCDATETIME())
                """);
        }

        int methodologyId;
        await using (var db = _builder.CreateContext())
        {
            var methodology = NewMethodology(yearLayout ? "NY" : "NR");
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();
            db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, doc.ColumnDefIds[1], methodology.Id, "Y", "{}"));
            db.CalculationRuns.Add(new CalculationRun(doc.ProjectId, 202602, null, DateTime.UtcNow, doc.DocumentId));
            db.CalculationRuns.Add(new CalculationRun(doc.ProjectId, 202603, null, DateTime.UtcNow));
            await db.SaveChangesAsync();
            methodologyId = methodology.Id;
        }

        await using var read = _builder.CreateContext();
        var periods = await new CalculationBindingStore(read)
            .ListBoundDocumentPeriodsAsync(methodologyId, new DateOnly(2026, 1, 1), null, CancellationToken.None);

        Assert.Equal([202602, 202603], periods.Where(p => p.DocumentId == doc.DocumentId).Select(p => p.PeriodKey));
    }

    private async Task AddRunsAsync(TestDocument doc, params int[] periodKeys)
    {
        await using var db = _builder.CreateContext();
        foreach (var key in periodKeys)
        {
            db.CalculationRuns.Add(new CalculationRun(doc.ProjectId, key, null, DateTime.UtcNow, doc.DocumentId));
        }

        await db.SaveChangesAsync();
    }

    private static Methodology NewMethodology(string prefix)
        => new(EcrCode.Create($"{prefix}_{Guid.NewGuid():N}"[..12]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Bound periods" }));
}
