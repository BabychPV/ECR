using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F10: who reads a registry by a formula of its template is found by looking up the documents concerned, or, when they are many, by reading
/// the index of all tables. The answer has to be the same.
/// </summary>
/// <remarks>
/// Mutations in <c>BindingMonthStore</c>: take <c>OR own.TemplateId IS NULL</c> out of <c>InstancesOfTables</c> - the document without a template is
/// missing; take the part with <c>doc.ProjectTemplateVersion</c> or with <c>doc.ProjectTemplate</c> out of <c>AskedProjects</c> - the moved project is
/// missing.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-registry-affected-list-cost")]
public sealed class RegistryImpactReadersTests(SqlServerFixture sql)
{
    /// <summary>A document with its template, one without, and one with a copy of the sheet: three tables of the same formula each in its own template.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_document_without_a_template_and_a_copy_of_a_sheet_are_found_both_ways(bool byDocument)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var named = await builder.BuildAsync(ct: CancellationToken.None);
        var unnamed = await builder.BuildAsync(ct: CancellationToken.None);
        var copied = await builder.BuildAsync(ct: CancellationToken.None);
        var unrelated = await builder.BuildAsync(ct: CancellationToken.None);
        await using var db = builder.CreateContext();
        await NameTemplateAsync(db, named);
        await NameTemplateAsync(db, copied);
        Assert.Null(await db.Documents.Where(d => d.Id == unnamed.DocumentId).Select(d => d.TemplateId).SingleAsync());
        var copy = await CopySheetAsync(db, copied);
        var registry = await RegistryReadByAsync(db, [named, unnamed, copied]);

        var found = await FoundAsync(db, registry, byDocument ? [named.TableDefId, unnamed.TableDefId, copied.TableDefId] : null);

        Assert.Equal(
            new[]
            {
                (named.DocumentId, named.TableDefId, 0L), (unnamed.DocumentId, unnamed.TableDefId, 0L), (copied.DocumentId, copied.TableDefId, 0L),
                (copied.DocumentId, copied.TableDefId, copy),
            }.Order(),
            found);
        Assert.DoesNotContain(found, r => r.DocumentId == unrelated.DocumentId);
    }

    /// <summary>
    /// The project itself has moved to a version of another template. Only its timeline, or the template attached to it, still names the version the
    /// tables of the document belong to.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task A_project_with_another_main_template_is_found_both_ways(bool inTimeline, bool byDocument)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var moved = await builder.BuildAsync(ct: CancellationToken.None);
        var newer = await builder.BuildAsync(ct: CancellationToken.None);
        await using var db = builder.CreateContext();
        await NameTemplateAsync(db, moved);
        if (inTimeline)
        {
            db.ProjectTemplateVersions.Add(new ProjectTemplateVersion(moved.ProjectId, moved.TemplateId, moved.PeriodKey.Value, moved.TemplateVersionId));
        }
        else
        {
            db.ProjectTemplates.Add(new ProjectTemplate(moved.ProjectId, moved.TemplateId, moved.TemplateVersionId));
        }

        await db.SaveChangesAsync();
        Assert.Equal(1, await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.Project SET TemplateVersionId = {newer.TemplateVersionId} WHERE Id = {moved.ProjectId};"));
        var registry = await RegistryReadByAsync(db, [moved]);

        var found = await FoundAsync(db, registry, byDocument ? [moved.TableDefId] : null);

        Assert.Equal((moved.DocumentId, moved.TableDefId, 0L), Assert.Single(found));
    }

    /// <summary>
    /// The statements the callers make of it are accepted by the server: a union with the results of methodologies, the approvals, the documents of
    /// some projects. A registry nobody reads gives nothing.
    /// </summary>
    [Fact]
    public async Task Every_caller_gets_the_document()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var reads = await builder.BuildAsync(ct: CancellationToken.None);
        await using var db = builder.CreateContext();
        await db.Periods.Where(p => p.ProjectId == reads.ProjectId).ExecuteUpdateAsync(s => s.SetProperty(p => p.State, PeriodState.Open));
        var registry = await RegistryReadByAsync(db, [reads]);
        var impact = new RegistryImpactStore(db);
        var year = reads.PeriodKey.Value / 100;

        long[] named = [reads.DocumentId];
        int[] projects = [reads.ProjectId];
        foreach (var rows in new[]
                 {
                     await impact.ListImpactedAsync(registry, null, int.MaxValue, CancellationToken.None),
                     await impact.ListImpactedAsync(registry, projects, 100, CancellationToken.None),
                     await impact.ListOfferedForDocumentsAsync(registry, named, CancellationToken.None),
                     await impact.ListImpactedForDocumentsAsync(registry, named, CancellationToken.None),
                     await impact.ListImpactedForYearAsync(registry, year, CancellationToken.None),
                     await impact.ListImpactedForYearAsync(registry, year, named, CancellationToken.None),
                 })
        {
            Assert.Equal((reads.DocumentId, reads.PeriodKey.Value), Assert.Single(rows.Select(r => (r.DocumentId, r.PeriodKey))));
        }

        var gas = new GasCompositionStore(db);
        int[] registries = [registry];
        Assert.Empty(await gas.ListLockedPeriodsAsync(registries, CancellationToken.None));
        await db.Periods.Where(p => p.ProjectId == reads.ProjectId).ExecuteUpdateAsync(s => s.SetProperty(p => p.State, PeriodState.Closed));
        Assert.Equal(reads.PeriodKey.Value, Assert.Single(await gas.ListLockedPeriodsAsync(registries, CancellationToken.None)).PeriodKey);

        var nobody = await RegistryReadByAsync(db, []);
        Assert.Empty(await impact.ListImpactedAsync(nobody, null, int.MaxValue, CancellationToken.None));
    }

    private static async Task<List<(long DocumentId, int TableDefId, long Copy)>> FoundAsync(EcrDbContext db, int registry, int[]? byDocument)
        => [.. (await RegistryImpactStore.FormulaReaders(db, [registry], byDocument).ToListAsync())
            .Select(r => (r.DocumentId, r.TableDefId, r.SheetCopyId ?? 0L)).Distinct().Order()];

    /// <summary>As the start of the application does (<c>99-epilogue.sql</c>).</summary>
    private static async Task NameTemplateAsync(EcrDbContext db, TestDocument document)
        => Assert.Equal(1, await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.Document SET TemplateId = {document.TemplateId} WHERE Id = {document.DocumentId};"));

    private static async Task<long> CopySheetAsync(EcrDbContext db, TestDocument document)
    {
        db.DocumentSheets.Add(new DocumentSheet(document.DocumentId, document.SheetDefId));
        await db.SaveChangesAsync();
        var copy = (await new DocumentSheetCopyStore(db).AddCopyAsync(document.DocumentId, document.SheetDefId, CancellationToken.None)).SheetCopyId;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
            SELECT {document.PeriodKey.Value}, NEXT VALUE FOR doc.TableInstanceSeq, {document.DocumentId}, {document.TableDefId}, SYSUTCDATETIME(), SYSUTCDATETIME(), {copy}
             WHERE NOT EXISTS (SELECT 1 FROM doc.TableInstance WHERE DocumentId = {document.DocumentId} AND SheetCopyId = {copy});
            """);
        return copy;
    }

    /// <summary>A changed registry that a formula of the first table of each document reads.</summary>
    private static async Task<int> RegistryReadByAsync(EcrDbContext db, IReadOnlyList<TestDocument> readers)
    {
        var registry = new RegistryDef(
            EcrCode.Create($"RR{Guid.NewGuid():N}"[..12].ToUpperInvariant()),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Registry" }),
            isTemporal: false);
        registry.MarkDataChanged(new DateTime(2026, 2, 1, 8, 0, 0, DateTimeKind.Utc));
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync();
        foreach (var reader in readers)
        {
            var formula = new FormulaDef(reader.TableDefId, FormulaScope.Column, $"REGCOUNT('{registry.Code}')", ExpressionDialect.Template);
            formula.AssignColumn(reader.ColumnDefIds[1]);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync();
            db.RegistryUses.Add(RegistryUse.ForTemplateFormula(formula.Id, registry.Id, null));
        }

        await db.SaveChangesAsync();
        return registry.Id;
    }
}
