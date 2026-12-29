// tests/Ecr.Infrastructure.Tests/Jobs/ReaderMonthMarksTests.ReaderKey.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>What the methodologies read is asked once for several documents with the same tables, but not for one that has a copy of the sheet.</summary>
public sealed partial class ReaderMonthMarksTests
{
    /// <summary>
    /// Two documents of one template version in one write, one of them has a copy of the sheet. The script reads the column of January by its code and fills a
    /// column of January. Without a copy only January shows that number, so no other month is out of date; in a copy every month shows its own one.
    /// Mutation: the key of <c>MethodologyReaders.LoadManyAsync</c> without <c>HasCopy</c> - both documents get the readers of the first one, red.
    /// </summary>
    /// <param name="copyFirst">Which of the two documents is asked for first.</param>
    [Theory]
    [Trait("Requirement", "fx-month-column-by-code")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Of_two_documents_written_together_only_the_one_with_a_copy_has_its_other_months_marked(bool copyFirst)
    {
        var plain = await ArrangeAsync(reads: Reads.MonthColumnByCode);
        await FillColumnOfJanuaryAsync(plain);
        var copied = await AddDocumentAsync(plain);
        await AddCopyAsync(copied);

        Scenario[] both = copyFirst ? [copied, plain] : [plain, copied];
        await using (var db = plain.Builder.CreateContext())
        {
            var marks = Marks(db, plain, metadata: await MetadataAsync(plain));
            using var edit = marks.FollowFormulas([Jan]);

            // The common column is written in both documents: here the readers of both are asked together. No script reads it.
            await marks.OnInputsWrittenAsync([.. both.Select(s => (s.Doc.DocumentId, Jan, s.Common))], CancellationToken.None);
            Assert.Empty(await MarkedAsync(plain));
            Assert.Empty(await MarkedAsync(copied));
            await marks.OnMonthInputsAsync([.. both.Select(s => (s.Doc.DocumentId, Jan, s.MonthColumn))], CancellationToken.None);
        }

        var (ofPlain, ofCopied) = (await MarkedAsync(plain), await MarkedAsync(copied));
        Assert.True(
            ofPlain.Count == 0 && ofCopied.SequenceEqual(LaterMonths),
            $"out of date without a copy: [{string.Join(", ", ofPlain)}], expected none; with a copy: [{string.Join(", ", ofCopied)}], "
            + $"expected [{string.Join(", ", LaterMonths)}]");
    }

    /// <summary>The methodology fills a column of January instead of one of the year, and its output is known.</summary>
    private static async Task FillColumnOfJanuaryAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var filled = new ColumnDef(
            s.Doc.TableDefId, EcrCode.Create("RES_M01"), new LocalizedText(new Dictionary<string, string> { ["en"] = "r" }), 41, CellDataType.Calculated);
        filled.SetMonth(true, 1);
        db.ColumnDefs.Add(filled);
        await db.SaveChangesAsync();
        await db.CalculationBindings.Where(b => b.TableDefId == s.Doc.TableDefId).ExecuteDeleteAsync();
        var methodology = await db.MethodologyVersions.Where(v => v.Id == s.MethodologyVersionId).Select(v => v.MethodologyId).SingleAsync();
        db.CalculationBindings.Add(new CalculationBinding(s.Doc.TableDefId, filled.Id, methodology, "OUT", "{}"));
        db.MethodologyOutputs.Add(new MethodologyOutput(s.MethodologyVersionId, EcrCode.Create("OUT"), await db.Units.Select(u => u.Id).FirstAsync(), 1));
        await db.SaveChangesAsync();
    }

    /// <summary>Another document of the same project and template version, calculated in the same months.</summary>
    private async Task<Scenario> AddDocumentAsync(Scenario s)
    {
        int[] months = [Jan, Feb, Mar];
        var ids = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", months.Length, CancellationToken.None);
        Scenario added;
        await using (var db = s.Builder.CreateContext())
        {
            var document = new Document(s.Doc.ProjectId, $"RK{ids}", 1, RunAt);
            db.Documents.Add(document);
            await db.SaveChangesAsync();
            for (var i = 0; i < months.Length; i++)
            {
                db.TableInstances.Add(new TableInstance(new PeriodKey(months[i]), ids + i, document.Id, s.Doc.TableDefId, RunAt));
            }

            await db.SaveChangesAsync();
            added = s with { Doc = s.Doc with { DocumentId = document.Id, TableInstanceId = ids } };
        }

        foreach (var month in months)
        {
            await CalculateAsync(added, month, RunAt);
        }

        return added;
    }
}
