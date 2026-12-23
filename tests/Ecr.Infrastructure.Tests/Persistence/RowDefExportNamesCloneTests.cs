// tests/Ecr.Infrastructure.Tests/Persistence/RowDefExportNamesCloneTests.cs
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ no-hardcode-templates (L-огляд #1208): клон версії копіює «назву для розрахунків» і запасні імена рядка — інакше нова
/// версія шаблону-джерела мовчки втрачала б імена показників (склад газу, методології). На реальній базі.
/// </summary>
/// <remarks>Мутація: <c>Set(row, nameof(RowDef.ExportName), null)</c> у циклі рядків <c>TemplateVersionCloner</c> — червоне.</remarks>
[Collection("SqlServer")]
public sealed class RowDefExportNamesCloneTests(SqlServerFixture sql)
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "no-hardcode-templates")]
    public async Task Клон_версії_копіює_назву_для_розрахунків_і_запасні_імена_рядка()
    {
        var ct = CancellationToken.None;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(ct: ct);
        const string aliases = """{"C6_C10_mass":2}""";

        await using (var setup = builder.CreateContext())
        {
            await setup.Database.ExecuteSqlRawAsync(
                "UPDATE cfg.RowDef SET ExportName = {0}, ExportAliasesJson = {1} WHERE Id = {2}",
                ["C6_1_mass", aliases, doc.RowDefIds[0]], ct);

            // integ-source-doc-reader-generic: the source reader settings are copied too (rule of the table, target of the row).
            await setup.Database.ExecuteSqlRawAsync(
                "UPDATE cfg.RowDef SET CalculationTarget = {0} WHERE Id = {1}; UPDATE cfg.TableDef SET ZeroInputMonthGivesZeroResults = 1 WHERE Id = {2}",
                ["C6", doc.RowDefIds[0], doc.TableDefId], ct);
        }

        int cloneId;
        await using (var db = builder.CreateContext())
        {
            cloneId = await new TemplateVersionStore(db).CloneAsync(
                doc.TemplateVersionId, "2.0.0.1", 1, new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc), ct);
        }

        await using var read = builder.CreateContext();
        var source = await read.RowDefs.AsNoTracking().SingleAsync(r => r.Id == doc.RowDefIds[0], ct);
        var cloned = await read.RowDefs.AsNoTracking()
            .Where(r => read.TableDefs.Any(t => t.Id == r.TableDefId
                && read.SheetDefs.Any(s => s.Id == t.SheetDefId && s.TemplateVersionId == cloneId)))
            .ToListAsync(ct);

        var copy = Assert.Single(cloned, r => r.RowKeyValue == source.RowKeyValue);
        Assert.NotEqual(source.Id, copy.Id);
        Assert.Equal("C6_1_mass", copy.ExportName);
        Assert.Equal(2, copy.ExportAliases["C6_C10_mass"]);
        Assert.All(cloned.Where(r => r.RowKeyValue != source.RowKeyValue), r => Assert.Null(r.ExportName));
        Assert.Equal("C6", copy.CalculationTarget);
        Assert.True(await read.TableDefs.Where(t => t.Id == copy.TableDefId).Select(t => t.ZeroInputMonthGivesZeroResults).SingleAsync(ct));
    }
}
