using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

public sealed partial class ConsistencyCheckJobDetectionTests
{
    /// <summary>
    /// "Nothing fills this column" is written down twice: in the nightly check and in the publication, which connects such columns
    /// (<see cref="TemplateConnectionStore.ListUnconnectedColumnsAsync"/>). Both give the same answer for each state of a calculated column.
    /// </summary>
    /// <remarks>Mutation: take one condition out of either of the two, or add one: the case that has it is red.</remarks>
    [Theory]
    [InlineData("nothing", true)]
    [InlineData("binding", false)]
    [InlineData("binding switched off", true)]
    [InlineData("formula of the column", false)]
    [InlineData("deleted formula", true)]
    [InlineData("formula of one cell", false)]
    [InlineData("formula of every row", true)] // Such a formula never writes a calculated column.
    [InlineData("deleted column", false)]
    [InlineData("deleted table", false)]
    [InlineData("deleted sheet", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_nightly_check_and_the_publication_name_the_same_columns_without_a_source(string state, bool unfilled)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(rowCount: 2, ct: CancellationToken.None);
        var (columnId, _, _) = await AddCalculatedColumnAsync(builder, doc);
        if (state.StartsWith("binding", StringComparison.Ordinal))
        {
            await BindMethodologyAsync(builder, doc, columnId);
        }

        await using (var db = builder.CreateContext())
        {
            await PutAsync(db, doc, columnId, state);
            await db.SaveChangesAsync(CancellationToken.None);
        }

        await RunJobAsync();

        await using var read = builder.CreateContext();
        var published = await new TemplateConnectionStore(read).ListUnconnectedColumnsAsync(doc.TemplateVersionId, CancellationToken.None);
        var nightly = await FindIssueAsync("UNBOUND_CALCULATED_COLUMN", "cfg.ColumnDef", columnId);
        Assert.Equal(
            (Nightly: unfilled, Publication: unfilled),
            (Nightly: nightly is not null, Publication: published.Any(c => c.ColumnDefId == columnId)));
    }

    private static async Task PutAsync(EcrDbContext db, TestDocument doc, int columnId, string state)
    {
        var now = new DateTime(2026, 1, 20, 10, 0, 0, DateTimeKind.Utc);
        switch (state)
        {
            case "binding switched off":
                (await db.CalculationBindings.SingleAsync(b => b.ColumnDefId == columnId)).Update("{}", isActive: false);
                break;
            case "formula of the column" or "deleted formula":
                var ofColumn = new FormulaDef(doc.TableDefId, FormulaScope.Column, "1", ExpressionDialect.Template);
                ofColumn.AssignColumn(columnId);
                if (state == "deleted formula")
                {
                    ofColumn.SoftDelete();
                }

                db.FormulaDefs.Add(ofColumn);
                break;
            case "formula of one cell":
                var ofCell = new FormulaDef(doc.TableDefId, FormulaScope.Cell, "1", ExpressionDialect.Template);
                ofCell.AssignCell(doc.RowDefIds[0], columnId);
                db.FormulaDefs.Add(ofCell);
                break;
            case "formula of every row":
                foreach (var row in doc.RowDefIds)
                {
                    var ofRow = new FormulaDef(doc.TableDefId, FormulaScope.Row, "1", ExpressionDialect.Template);
                    ofRow.AssignRow(row);
                    db.FormulaDefs.Add(ofRow);
                }

                break;
            case "deleted column":
                (await db.ColumnDefs.SingleAsync(c => c.Id == columnId)).SoftDelete(1, now);
                break;
            case "deleted table":
                (await db.TableDefs.SingleAsync(t => t.Id == doc.TableDefId)).SoftDelete(1, now);
                break;
            case "deleted sheet":
                (await db.SheetDefs.SingleAsync(s => s.Id == doc.SheetDefId)).SoftDelete(1, now);
                break;
        }
    }
}
