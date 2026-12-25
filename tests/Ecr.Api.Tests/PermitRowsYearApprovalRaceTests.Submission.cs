using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The first opening of January, which brings the three rows of the permit, against the submission of March of the same year sheet: whoever
/// is first, both end, and the rows are there once.
/// </summary>
public sealed partial class PermitRowsYearApprovalRaceTests
{
    /// <param name="openingFirst">The opening is held right before its commit; otherwise the submission is.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task First_opening_of_a_month_and_a_submission_both_end(bool openingFirst)
    {
        var s = await ArrangeAsync(withValues: true, opened: false).ConfigureAwait(true);
        try
        {
            await using (var db = Context())
            {
                await db.ApprovalStates.Where(a => a.DocumentId == s.Doc.DocumentId).ExecuteDeleteAsync().ConfigureAwait(true);
            }

            var gate = new CommitGate();
            using var app = AppWith(gate);
            using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);

            // March is opened before January: opened after it, March cannot be opened at all today, and that is another test
            // (PendingChangeNumberTests.A_later_month_of_a_year_sheet_with_rows_of_a_permit_opens). January is still opened for the first time.
            await using (var before = app.Services.CreateAsyncScope())
            {
                await before.ServiceProvider.GetRequiredService<IRowStore>()
                    .EnsureTableInstancesAsync(s.Doc.DocumentId, new PeriodKey(March), CancellationToken.None).ConfigureAwait(true);
            }

            await using var scope = app.Services.CreateAsyncScope();
            Task Open() => scope.ServiceProvider.GetRequiredService<IRowStore>()
                .EnsureTableInstancesAsync(s.Doc.DocumentId, new PeriodKey(January), CancellationToken.None);
            Task<HttpResponseMessage> Submit() => client.PostAsJsonAsync(
                new Uri($"/api/v1/documents/{s.Doc.DocumentId}/submit", UriKind.Relative),
                new { sheetDefId = s.Doc.SheetDefId, periodKey = March, acknowledgeWarnings = true });

            Task opening;
            Task<HttpResponseMessage> submitting;
            bool waited;
            try
            {
                if (openingFirst)
                {
                    gate.HoldFirstCommitOf(scope.ServiceProvider.GetRequiredService<EcrDbContext>());
                    opening = Open();
                    Assert.Same(gate.Reached, await Task.WhenAny(gate.Reached, opening, Task.Delay(TimeSpan.FromMinutes(1))).ConfigureAwait(true));
                    submitting = Submit();
                    waited = await WaitsForSheetAsync(submitting).ConfigureAwait(true);
                }
                else
                {
                    gate.HoldWhen(db => db.ChangeTracker.Entries<ApprovalState>()
                        .Any(e => e.Entity.DocumentId == s.Doc.DocumentId && e.Entity.Status == DocumentStatus.Submitted));
                    submitting = Submit();
                    if (await Task.WhenAny(gate.Reached, submitting, Task.Delay(TimeSpan.FromMinutes(1))).ConfigureAwait(true) != gate.Reached)
                    {
                        Assert.Fail(submitting.IsCompleted
                            ? await (await submitting.ConfigureAwait(true)).Content.ReadAsStringAsync().ConfigureAwait(true)
                            : "the submission did not reach its commit");
                    }

                    opening = Open();
                    waited = await WaitsForSheetAsync(opening).ConfigureAwait(true);
                }
            }
            finally
            {
                gate.Release();
            }

            var refusal = await Record.ExceptionAsync(() => opening.WaitAsync(TimeSpan.FromMinutes(2))).ConfigureAwait(true);
            using var answer = await submitting.WaitAsync(TimeSpan.FromMinutes(2)).ConfigureAwait(true);
            await using var after = Context();
            var march = await after.ApprovalStates.AsNoTracking()
                .Where(a => a.DocumentId == s.Doc.DocumentId && a.PeriodKey == March).Select(a => (DocumentStatus?)a.Status)
                .SingleOrDefaultAsync().ConfigureAwait(true);
            var rows = await after.TableRows.AsNoTracking()
                .Where(r => r.PeriodKeyValue == January && !r.IsDeleted
                            && after.TableInstances.Any(i => i.Id == r.TableInstanceId && i.DocumentId == s.Doc.DocumentId))
                .Select(r => r.RowKeyValue).ToListAsync().ConfigureAwait(true);
            var text = $"{(openingFirst ? "The opening" : "The submission")} was first, the other one waited: {waited}. Submission of March: "
                       + $"{(int)answer.StatusCode}, March is {march}; opening of January: {refusal?.Message ?? "done"}; January has {rows.Count} "
                       + $"rows of 3 [{string.Join(",", rows)}]. {await answer.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}";
            output.WriteLine(text);

            if (openingFirst)
            {
                // The rows of the permit came with a recalculation of the document: March waits for it and is told so.
                Assert.True(answer.StatusCode == HttpStatusCode.UnprocessableEntity && march is null, text);
                Assert.Contains("err.ECR-SUB-4221.ownRecalculationPending", text, StringComparison.Ordinal);
            }
            else
            {
                Assert.True(answer.IsSuccessStatusCode && march == DocumentStatus.Submitted, text);
            }

            Assert.True(refusal is null, text);
            Assert.True(rows.Count == 3 && rows.Distinct().Count() == 3, text);
        }
        finally
        {
            await ResetAsync(s).ConfigureAwait(true);
        }
    }
}
