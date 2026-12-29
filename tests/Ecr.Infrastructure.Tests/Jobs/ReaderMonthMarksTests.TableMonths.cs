// tests/Ecr.Infrastructure.Tests/Jobs/ReaderMonthMarksTests.TableMonths.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>A script takes a month column from a table it reads by name: the months that take the changed one are out of date, the others are not.</summary>
public sealed partial class ReaderMonthMarksTests
{
    /// <summary>
    /// January changes. Mutations: <c>ReaderMonthMarks.MarkByTablesAsync</c> that does nothing - every case with a mark is red; <c>MayRead</c> not
    /// asked in <c>ChangedNames.IsReadFromIn</c> - the cases without one are red.
    /// </summary>
    /// <param name="expression">The script; the column of January is <c>QTY</c> with its month, or <c>QTY_M01</c>.</param>
    /// <param name="expected">The marked ones of the later months.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData("Sum(T.QTY[1])", new[] { Feb, Mar })]
    [InlineData("Sum(T.QTY[2])", new int[0])]
    [InlineData("Sum(T.QTY[period.Month])", new int[0])]
    [InlineData("Sum(T.QTY[period.Month - 1])", new[] { Feb })]
    [InlineData("Sum(T.QTY[period.Month]) + Sum(T.QTY[period.Month - 2])", new[] { Mar })]
    [InlineData("Sum(T.QTY[period.Month > 1 ? 1 : 2])", new[] { Feb, Mar })]
    [InlineData("Sum(T.QTY_M01)", new[] { Feb, Mar })]
    [InlineData("Sum(T.OTHER)", new int[0])]
    public async Task A_month_taken_from_a_table_read_by_name_marks_the_months_that_take_it(string expression, int[] expected)
    {
        foreach (var how in new[] { "typed", "written", "failed" })
        {
            var s = await ArrangeAsync(reads: Reads.OtherColumn);
            await ReadTableByNameAsync(s, expression);
            int source;
            await using (var arrange = s.Builder.CreateContext())
            {
                var column = new ColumnDef(
                    s.Doc.TableDefId, EcrCode.Create("SRC_M01"), new LocalizedText(new Dictionary<string, string> { ["en"] = "s" }), 41, CellDataType.Decimal);
                column.SetMonth(true, 1);
                arrange.ColumnDefs.Add(column);
                await arrange.SaveChangesAsync();
                source = column.Id;
            }

            await AddFormulaAsync(s, source, s.MonthColumn, kind: 0, offset: null);
            using var memory = new MemoryCache(new MemoryCacheOptions());
            await using (var db = s.Builder.CreateContext())
            {
                var marks = Marks(db, s, metadata: new MetadataCache(memory, db));
                using var edit = marks.FollowFormulas([Jan]);
                await (how switch
                {
                    "typed" => marks.OnMonthInputsAsync([(s.Doc.DocumentId, Jan, s.MonthColumn)], CancellationToken.None),
                    "written" => marks.OnFormulasWrittenAsync([(s.Doc.DocumentId, Jan, s.MonthColumn)], CancellationToken.None),
                    _ => marks.OnEditFailedAsync(s.Doc.DocumentId, [(Jan, source)], [], CancellationToken.None),
                });
            }

            Assert.Equal((how, string.Join(',', expected)), (how, string.Join(',', await MarkedAsync(s))));
        }
    }
}
