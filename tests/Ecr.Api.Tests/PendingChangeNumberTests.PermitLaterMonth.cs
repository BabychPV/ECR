using System.Net;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>A sheet of the year whose rows come from a permit: January is opened, then February.</summary>
public sealed partial class PendingChangeNumberTests
{
    /// <summary>
    /// January has the three rows of the permit. A person opens February of the same year: the page opens and has the same three rows, each once.
    /// </summary>
    [Fact]
    public async Task A_later_month_of_a_year_sheet_with_rows_of_a_permit_opens()
    {
        var (doc, h) = await PermitDocumentAsync();
        await using var _ = h;
        await using var db = Context();
        try
        {
            var userName = await YearOfPermitAsync(doc);
            using var app = FailFirstEnqueue.StoppedQueueHost(sql, plan: null);
            await using (var scope = app.Services.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<IRowStore>()
                    .EnsureTableInstancesAsync(doc.DocumentId, January, CancellationToken.None);
            }

            var january = await RowsAsync(January.Value);
            Assert.Equal(3, january.Count);

            using var client = await SignInAsync(app, userName);
            using var response = await client.GetAsync(new Uri($"/api/v1/documents/{doc.DocumentId}/tables?periodKey=202602", UriKind.Relative));
            var answer = await response.Content.ReadAsStringAsync();
            var february = await RowsAsync(202602);
            Assert.True(
                response.StatusCode == HttpStatusCode.OK && february.SequenceEqual(january),
                $"January has the rows of the permit [{string.Join(", ", january)}]. The person opens February: {(int)response.StatusCode}, February "
                + $"has the rows [{string.Join(", ", february)}]. {answer}\n{app.ErrorsText}");
        }
        finally
        {
            await YearLayoutCleanup.ResetAsync(db, [doc.TemplateVersionId]);
        }

        Task<List<string>> RowsAsync(int period)
            => db.TableRows.AsNoTracking()
                .Where(r => r.PeriodKeyValue == period && !r.IsDeleted
                            && db.TableInstances.Any(i => i.Id == r.TableInstanceId && i.DocumentId == doc.DocumentId))
                .Select(r => r.RowKeyValue).OrderBy(k => k).ToListAsync();
    }
}
