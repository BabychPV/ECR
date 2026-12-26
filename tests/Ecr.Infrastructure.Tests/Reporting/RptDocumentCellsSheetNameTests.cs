// tests/Ecr.Infrastructure.Tests/Reporting/RptDocumentCellsSheetNameTests.cs
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Domain.Entities.Documents;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// b30 AC-5: <c>rpt.v_DocumentCells</c> (довга вʼюха, гілки doc.* і arc.*) раніше рахувала назву аркуша групи корельованим
/// скалярним агрегатом по doc.DocumentSheet НА КОЖЕН рядок; тепер - один наборовий LEFT JOIN із групуванням (як у вʼюхах
/// шаблонів, b29). Імена колонок і значення не змінились: «Назва» без копій і «Назва N» у документі з копіями.
/// </summary>
/// <remarks>
/// Мутація: повернути корельований підзапит (<c>FROM doc.DocumentSheet AS g WHERE g.DocumentId = d.Id</c>) в одну з гілок -
/// тест форми червоний. Лічильник читань DocumentSheet друкується у вивід (STATISTICS IO).
/// </remarks>
[Collection("SqlServer")]
public sealed class RptDocumentCellsSheetNameTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private static readonly Regex TableReads = new(@"Table 'DocumentSheet'\. Scan count (\d+), logical reads (\d+)", RegexOptions.Compiled);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Назва_аркуша_у_довгій_вʼюсі_читається_наборово_а_імена_й_значення_ті_самі()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var docs = new List<TestDocument>();
        for (var i = 0; i < 6; i++)
        {
            docs.Add(await builder.BuildAsync(periodKey: 209911));
        }

        await using (var db = sql.CreateContext())
        {
            var originals = docs.Select(d => new DocumentSheet(d.DocumentId, d.SheetDefId)).ToList();
            db.DocumentSheets.AddRange(originals);
            await db.SaveChangesAsync();
            // Копії - лише у перших двох документах: їхній оригінал показується як «Назва 1».
            db.DocumentSheets.AddRange(originals.Take(2).Select(o => o.CreateCopy(2)));
            await db.SaveChangesAsync();
        }

        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        foreach (var d in docs)
        {
            await using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric) "
                                 + "VALUES (@p, @r, @c, @t, 1.5)";
            insert.Parameters.AddWithValue("@p", d.PeriodKey.Value);
            insert.Parameters.AddWithValue("@r", d.RowIds[0]);
            insert.Parameters.AddWithValue("@c", d.ColumnDefIds[0]);
            insert.Parameters.AddWithValue("@t", d.TableDefId);
            await insert.ExecuteNonQueryAsync();
        }

        var ids = string.Join(',', docs.Select(d => d.DocumentId.ToString(CultureInfo.InvariantCulture)));
        long scans = 0;
        long reads = 0;
        var raw = new System.Text.StringBuilder();
        connection.InfoMessage += (_, e) =>
        {
            raw.AppendLine(e.Message);
            foreach (Match m in TableReads.Matches(e.Message))
            {
                scans += long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                reads += long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            }
        };
        var names = new Dictionary<long, string>();
        await using (var io = connection.CreateCommand())
        {
            io.CommandText = "SET STATISTICS IO ON";
            await io.ExecuteNonQueryAsync();
        }

        await using (var read = connection.CreateCommand())
        {
            read.CommandText = $"SET STATISTICS IO ON; SELECT DocumentId, SheetDisplayName FROM rpt.v_DocumentCells WHERE DocumentId IN ({ids}) OPTION (RECOMPILE)";
            await using var reader = await read.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                names[reader.GetInt64(0)] = reader.GetString(1);
            }

            while (await reader.NextResultAsync())
            {
            }
        }

        await using (var io = connection.CreateCommand())
        {
            io.CommandText = "SET STATISTICS IO OFF";
            await io.ExecuteNonQueryAsync();
        }

        await using var definition = connection.CreateCommand();
        definition.CommandText = "SELECT OBJECT_DEFINITION(OBJECT_ID(N'rpt.v_DocumentCells'))";
        var text = (string)(await definition.ExecuteScalarAsync())!;
        var joins = Regex.Count(text, @"\) AS gsn\s+ON gsn\.DocumentId = d\.Id AND gsn\.SheetDefId = sd\.Id");
        output.WriteLine(raw.ToString());
        output.WriteLine($"cells={names.Count} DocumentSheet scans={scans} reads={reads} gsnJoins={joins}");

        // Hot and archived: one join per part. The two parts with computed copies of other months are gone: every value stands once, under the
        // month that owns it (area-f-owner-month-once). The third part is new (F60, area-f-late-column): the numbers of a column added after a month was
        // approved, under the first month that has it. Its names are joined as a set too, and without such columns it reads no sheet names at all.
        Assert.Equal(3, joins);
        Assert.DoesNotContain("FROM doc.DocumentSheet AS g WHERE g.DocumentId = d.Id", text, StringComparison.Ordinal);
        Assert.Equal(docs.Count, names.Count);
        var sheetNames = new Dictionary<int, string>();
        await using (var db = sql.CreateContext())
        {
            foreach (var d in docs)
            {
                var def = await db.SheetDefs.AsNoTracking().SingleAsync(x => x.Id == d.SheetDefId);
                sheetNames[d.SheetDefId] = def.NameL10n.Values["en"];
            }
        }

        for (var i = 0; i < docs.Count; i++)
        {
            Assert.Equal(sheetNames[docs[i].SheetDefId] + (i < 2 ? " 1" : string.Empty), names[docs[i].DocumentId]);
        }
    }
}
