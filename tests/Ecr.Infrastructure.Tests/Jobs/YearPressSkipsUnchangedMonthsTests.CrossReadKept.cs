using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// The condition for keeping the answer of <c>CrossReadRulesAsync</c> per version: nothing that writes to a PUBLISHED version changes it.
/// The server itself refuses a change of a formula or of a column's kind and table; the start-up repair of the source edges does write
/// to published versions, but its edges never enter the answer.
/// </summary>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    [Fact]
    public async Task The_cross_read_answer_of_a_published_version_is_not_changed_by_a_direct_write_or_by_the_start_up_repair()
    {
        var builder = new TestDocumentBuilder(Sql.ConnectionString);
        var document = await builder.BuildAsync(monthColumns: 6);
        var monthColumn = await ColumnAsync(document.TableDefId, CellDataType.Calculated, month: 7);
        await DependencyAsync(document.TableDefId, kind: 0, table: document.TableDefId, column: monthColumn, offset: null);
        await DependencyAsync(document.TableDefId, kind: 1, table: document.TableDefId, column: null, offset: null);

        int formulaId;
        int otherTable;
        await using (var db = Sql.CreateContext())
        {
            // An edge as it was written before the source table was recorded: the start-up repair describes it and adds the missing ones.
            var source = await db.Templates.AsNoTracking().OrderBy(t => t.Id).Select(t => new { t.Id, t.Code }).FirstAsync();
            var target = await ColumnAsync(document.TableDefId, CellDataType.Formula, month: null);
            var formula = new FormulaDef(
                document.TableDefId, FormulaScope.Column, $"DOCVALUE('{source.Code}', 'T', 'R1')", ExpressionDialect.Template);
            formula.AssignColumn(target);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync();
            formulaId = formula.Id;

            var edge = FormulaDependency.ForFormula(formulaId, FormulaDependency.SourceDocumentKind, null, source.Code, null, null, null, 0);
            edge.BindSourceTemplate(source.Id);
            db.FormulaDependencies.Add(edge);
            await db.SaveChangesAsync();

            var other = new TableDef(
                document.SheetDefId, EcrCode.Create($"PLAIN_{Guid.NewGuid().ToString("N")[..8]}"),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "plain" }), 2, TableLayoutKind.Static, TableRowMode.Fixed);
            db.TableDefs.Add(other);
            await db.SaveChangesAsync();
            otherTable = other.Id;
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 WHERE Id = {document.TemplateVersionId}");
        }

        var before = await AnswerAsync(builder, document.TemplateVersionId);
        Assert.Contains(before, x => x.Contains("MonthColumn = True", StringComparison.Ordinal));

        string[] writes =
        [
            $"UPDATE cfg.FormulaDef SET Expression = N'2' WHERE Id = {formulaId}",
            $"UPDATE cfg.FormulaDef SET IsDeleted = 1 WHERE Id = {formulaId}",
            $"UPDATE cfg.ColumnDef SET DataType = 0 WHERE Id = {monthColumn}",
            $"UPDATE cfg.ColumnDef SET TableDefId = {otherTable} WHERE Id = {monthColumn}",
        ];
        foreach (var write in writes)
        {
            await using var db = Sql.CreateContext();
            var refused = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlRawAsync(write));
            Assert.InRange(refused.Number, 50001, 50005);
        }

        await using (var db = Sql.CreateContext())
        {
            var repaired = await new SourceReadEdgesBackfill(db) { OnlyFormulas = [formulaId], OnlyMethodologyVersions = [] }
                .RunAsync(CancellationToken.None);
            Assert.True(repaired > 0, "The start-up repair wrote nothing, so the test proves nothing.");
        }

        Assert.Equal(before, await AnswerAsync(builder, document.TemplateVersionId));
    }

    private async Task<List<string>> AnswerAsync(TestDocumentBuilder builder, int versionId)
    {
        await using var db = builder.CreateContext();
        var answer = await NewJob(builder, db, Press, null, null, null).CrossReadRulesAsync([versionId], CancellationToken.None);
        Assert.NotNull(answer);
        return [.. answer!.Select(x => x.ToString()).Order(StringComparer.Ordinal)];
    }
}
