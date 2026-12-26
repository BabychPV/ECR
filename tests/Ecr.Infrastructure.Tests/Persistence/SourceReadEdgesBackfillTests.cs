using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ no-hardcode PR3: дозапис таблиці / довідника R у ребра <c>DOCVALUE</c> наявних формул шаблону (ребро до PR3 — без опису)
/// і ребер опублікованої версії методології-скрипта. Синтетичні шаблон-джерело, таблиця, довідник; форма текстів — як у Land
/// (міст через довідник) і FLERT (літерал потоку). Другий прохід — 0 змін (upgrade ×2).
/// </summary>
/// <remarks>
/// Мутації (локально, build OK): <c>BindSourceRead</c> не ставить <c>SourceTableDefId</c> → CHECK <c>CK_FDep_SourceRead</c>,
/// дозапис 0 — обидва тести червоні; вибірка формул без умови <c>SourceTableKind IS NULL</c> → другий прохід ≠ 0, червоне.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Directive", "no-hardcode-templates")]
public sealed class SourceReadEdgesBackfillTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2097, 3, 10, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>A published version is repaired too: it is the one exception of <c>TR_FormulaDependency_Immutable</c>.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Ребро_формули_до_PR3_отримує_таблицю_і_довідник_ідемпотентно(bool published)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var (source, sourceCode, tableCode, registryId, registryCode) = await SourceAsync(builder);
        var consumer = await builder.BuildAsync(columnCount: 1);
        int formulaId;
        await using (var db = builder.CreateContext())
        {
            var formula = new FormulaDef(consumer.TableDefId, FormulaScope.Column,
                $"DOCVALUE('{sourceCode}', '{tableCode}', 'R1') + DOCVALUE('{sourceCode}', REGFIELD(REGFIND('{registryCode}', 'Fuel gas'), 'PREFIX'), 'R1')",
                ExpressionDialect.Template);
            formula.AssignColumn(consumer.ColumnDefIds[0]);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync();
            formulaId = formula.Id;

            // Ребро так, як його писала публікація до PR3: шаблон без таблиці; ще ребро комірки з найбільшою позицією.
            var edge = FormulaDependency.ForFormula(formulaId, FormulaDependency.SourceDocumentKind, null, sourceCode, null, null, null, 0);
            edge.BindSourceTemplate(source.TemplateId);
            db.FormulaDependencies.AddRange(
                edge, FormulaDependency.ForFormula(formulaId, 0, consumer.TableDefId, "R1", consumer.ColumnDefIds[0], null, null, 5));
            await db.SaveChangesAsync();
            if (published)
            {
                await db.Database.ExecuteSqlAsync(
                    $"UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = CreatedByUserId WHERE Id = {consumer.TemplateVersionId}");
            }
        }

        await using (var db = builder.CreateContext())
        {
            Assert.Equal(2, await new SourceReadEdgesBackfill(db) { OnlyFormulas = [formulaId], OnlyMethodologyVersions = [] }
                .RunAsync(CancellationToken.None));
        }

        await using (var db = builder.CreateContext())
        {
            Assert.Equal(0, await new SourceReadEdgesBackfill(db) { OnlyFormulas = [formulaId], OnlyMethodologyVersions = [] }
                .RunAsync(CancellationToken.None));
            var edges = await db.FormulaDependencies.AsNoTracking()
                .Where(d => d.FormulaDefId == formulaId && d.DependsOnKind == FormulaDependency.SourceDocumentKind)
                .OrderBy(d => d.SortOrder).ToListAsync();

            Assert.Equal(
                [
                    (0, FormulaDependency.SourceTableLiteral, (int?)source.TableDefId, (int?)null, (string?)null, (int?)source.TemplateId),
                    (6, FormulaDependency.SourceTableRegistry, null, registryId, "PREFIX", source.TemplateId),
                ],
                edges.Select(e => (e.SortOrder, e.SourceTableKind!.Value, e.SourceTableDefId, e.SourceRegistryDefId, e.SourceRegistryField, e.SourceTemplateId)));

            // The repair is the only exception: any other change of the edges of a published version is still refused.
            if (published)
            {
                var refused = await Assert.ThrowsAsync<SqlException>(
                    () => db.Database.ExecuteSqlAsync($"DELETE FROM cfg.FormulaDependency WHERE FormulaDefId = {formulaId}"));
                Assert.Equal(50008, refused.Number);
            }
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Версія_методології_скрипт_отримує_ребра_DOCVALUE_ідемпотентно()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var (source, sourceCode, tableCode, _, _) = await SourceAsync(builder);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        int versionId;
        await using (var db = builder.CreateContext())
        {
            var methodology = new Methodology(EcrCode.Create("MSR_" + tag), Name("m"));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();

            var text = $"rows from SRC;\noutput Y: kg = row.Volume * DOCVALUE(\"{sourceCode}\", \"{tableCode}\", \"R1\")"
                       + $" * DOCVALUE(\"{sourceCode}\", row.Stream, \"R1\");";
            var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
            version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off);
            version.SetScript(text, ScriptCompiler.Hash(text));
            version.Publish(2, "test", new DateOnly(2097, 1, 1), testsPassed: true, Now);
            db.MethodologyVersions.Add(version);
            await db.SaveChangesAsync();
            versionId = version.Id;
        }

        await using (var db = builder.CreateContext())
        {
            Assert.Equal(2, await new SourceReadEdgesBackfill(db) { OnlyFormulas = [], OnlyMethodologyVersions = [versionId] }
                .RunAsync(CancellationToken.None));
        }

        await using (var db = builder.CreateContext())
        {
            Assert.Equal(0, await new SourceReadEdgesBackfill(db) { OnlyFormulas = [], OnlyMethodologyVersions = [versionId] }
                .RunAsync(CancellationToken.None));
            var edges = await db.FormulaDependencies.AsNoTracking()
                .Where(d => d.SourceKind == FormulaDependency.MethodologyVersionSource && d.MethodologyVersionId == versionId)
                .OrderBy(d => d.SortOrder).ToListAsync();

            // Таблиця з поля рядка (row.Stream) — невідома статично: «усі таблиці шаблону».
            Assert.Equal(
                [(FormulaDependency.SourceTableAny, (int?)null), (FormulaDependency.SourceTableLiteral, (int?)source.TableDefId)],
                edges.Select(e => (e.SourceTableKind!.Value, e.SourceTableDefId)));
            Assert.All(edges, e => Assert.Equal(source.TemplateId, e.SourceTemplateId));
        }
    }

    /// <summary>Шаблон-джерело з опублікованою версією (таблиця <c>TBLn</c>) і довідник R.</summary>
    private static async Task<(TestDocument Source, string Code, string Table, int RegistryId, string RegistryCode)> SourceAsync(
        TestDocumentBuilder builder)
    {
        var source = await builder.BuildAsync(columnCount: 1);
        await using var db = builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = CreatedByUserId WHERE Id = {source.TemplateVersionId}");
        var code = await db.Templates.Where(t => t.Id == source.TemplateId).Select(t => t.Code).SingleAsync();
        var table = await db.TableDefs.Where(t => t.Id == source.TableDefId).Select(t => t.Code).SingleAsync();
        var registry = new RegistryDef(EcrCode.Create("RSR_" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()), Name("r"), isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync();
        return (source, code, table, registry.Id, registry.Code);
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
