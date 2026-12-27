using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// Own tests of architecture rule 6 (<see cref="LayerRulesTests.Правило_6_у_застосунку_немає_ToList_без_Take"/>):
/// the guard must decide "bounded or not" by the query, not by the letter case of a keyword.
/// </summary>
/// <remarks>
/// Statements are synthetic snippets, run through the same <see cref="SourceTree.CodeLines"/> and statement
/// splitting as production code. Multi-line raw SQL strings keep their inner lines, so a SQL <c>WHERE</c> written
/// in upper case is exactly what the rule sees there.
/// ⚠ A raw-SQL line must not end with an interpolation hole (<c>{id}</c>): the statement splitter cuts at a trailing
/// <c>}</c>, and the query would then not reach the rule as one statement.
/// </remarks>
public sealed class LayerRulesRule6Tests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [InlineData("upper-case SQL WHERE", "var rows = await db.Database.SqlQuery<Row>($\"\"\"\n    SELECT Id\n    FROM doc.Row\n    WHERE DocumentId = {id} AND IsDeleted = 0\n    \"\"\").ToListAsync(ct);", false)]
    [InlineData("mixed-case SQL Where", "var rows = await db.Database.SqlQuery<Row>($\"\"\"\n    SELECT Id FROM doc.Row\n    Where DocumentId = {id} AND IsDeleted = 0\n    \"\"\").ToListAsync(ct);", false)]
    [InlineData("query syntax where", "var rows = await (from r in db.Rows\n    where r.DocumentId == id\n    select r).ToListAsync(ct);", false)]
    [InlineData("method Where", "var rows = await db.Rows.Where(r => r.DocumentId == id).ToListAsync(ct);", false)]
    [InlineData("method Take", "var rows = await db.Rows.OrderBy(r => r.Id).Take(50).ToListAsync(ct);", false)]
    [InlineData("whole table", "var rows = await db.Rows.ToListAsync(ct);", true)]
    [InlineData("whole table, raw SQL without a filter", "var rows = await db.Database.SqlQuery<Row>($\"\"\"\n    SELECT Id\n    FROM doc.Row\n    \"\"\").ToListAsync(ct);", true)]
    [InlineData("a filter before an anonymous object with a query inside", "var rows = await db.Rows\n    .Where(r => r.DocumentId == id)\n    .Select(r => new\n    {\n        r.Id,\n        HasCells = db.Cells.Any(c => c.RowId == r.Id),\n    })\n    .ToListAsync(ct);", false)]
    [InlineData("query syntax: a filter before an anonymous object", "var rows = await (from r in db.Rows\n    where r.DocumentId == id\n    select new\n    {\n        r.Id,\n    })\n    .ToListAsync(ct);", false)]
    [InlineData("an anonymous object without a filter", "var rows = await db.Rows\n    .Select(r => new\n    {\n        r.Id,\n    })\n    .ToListAsync(ct);", true)]
    [InlineData("a filter before a named object with properties", "var rows = await db.Rows\n    .Where(r => r.DocumentId == id)\n    .Select(r => new RowRef(\n        r.Id, Names.Of(r.Id))\n    {\n        HasCells = db.Cells.Any(c => c.RowId == r.Id),\n    })\n    .ToListAsync(ct);", false)]
    [InlineData("a filter before the body of a loop does not count", "foreach (var one in ids.Where(i => i > 0).Select(i => new Key(i)))\n{\n    var rows = await db.Rows.ToListAsync(ct);\n}", true)]
    [InlineData("a filter of the statement before does not count", "var one = db.Rows.Where(r => r.Id == id).Select(r => new { r.Id });\nvar rows = await db.Rows.ToListAsync(ct);", true)]
    [InlineData("word containing where is not a filter", "var rows = await db.Rows.Select(r => r.Somewhere).ToListAsync(ct);", true)]
    public void Правило_6_межу_розпізнано_незалежно_від_регістру(string name, string statement, bool unbounded)
    {
        var file = new SourceFile("src/Ecr.Infrastructure/Sample.cs", $"class Sample\n{{\n{statement}\n}}\n");

        var offenders = LayerRulesTests.Rule6Offenders([file]);

        Assert.True(
            unbounded == (offenders.Count == 1),
            $"{name}: expected {(unbounded ? "one offender" : "no offenders")}, got [{string.Join("; ", offenders)}]");
    }
}
