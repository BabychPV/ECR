// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.SourceCopyOfMonth.cs
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    /// <summary>
    /// A source with an instance a month and month columns: March of the source is empty in its own instance, so the reader takes the number of
    /// March from the instance of January. Whoever changes it there changes March of the reader, and no other month.
    /// </summary>
    /// <remarks>January itself is on the screen: its own instance was changed, so the source of January counts as changed as before.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Finding", "H04")]
    public async Task A_number_of_March_changed_in_the_January_instance_of_the_source_wakes_March_only(bool marchHasInstance)
    {
        _withGraph = true;
        var (builder, document) = await ArrangeAsync();
        var (source, _) = await ConsumerReadsSourceAsync(builder, document, "month");
        try
        {
            var january = await builder.AddPeriodInstanceAsync(source, new PeriodKey(202601));
            var march = source.MonthColumnDefIds[2];
            await using var db = Sql.CreateContext();
            await db.Database.ExecuteSqlAsync($"""
                UPDATE cfg.TemplateVersion SET Layout = 1 WHERE Id = {source.TemplateVersionId};
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
                VALUES (202601, {january.RowIds[0]}, {march}, {source.TableDefId}, 1.5, 0, 0);
                """);
            if (!marchHasInstance)
            {
                await db.Database.ExecuteSqlAsync($"""
                    DELETE FROM doc.TableRow WHERE PeriodKey = 202603 AND TableInstanceId = {source.TableInstanceId};
                    DELETE FROM doc.TableInstance WHERE PeriodKey = 202603 AND Id = {source.TableInstanceId};
                    """);
            }

            Assert.Equal(Months, (await PressAsync(builder, document, screen: 202601, SeenSource, full: true)).Steps);

            await db.Database.ExecuteSqlAsync($"""
                UPDATE doc.CellValue SET ValueNumeric = 2.5
                 WHERE PeriodKey = 202601 AND TableRowId = {january.RowIds[0]} AND ColumnDefId = {march};
                UPDATE doc.TableRow SET IsDeleted = IsDeleted WHERE PeriodKey = 202601 AND Id = {january.RowIds[0]};
                """);
            await CellChangeAsync(
                source with { RowIds = january.RowIds }, 202601, march, Application.Documents.CellChangeOrigins.UserEdit, SeenSource.AddMinutes(1));

            var first = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));
            var second = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(10));

            Assert.Equal([202601, 202603], first.Steps);
            Assert.Equal([202601], second.Steps);
        }
        finally
        {
            await using var db = Sql.CreateContext();
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Layout = 0 WHERE Id = {source.TemplateVersionId}");
        }
    }
}
