// tests/Ecr.Infrastructure.Tests/Jobs/ReaderMonthMarksTests.RunEnds.cs
using System.Data.Common;
using Ecr.Application.Documents;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>fx-common-column-freshness: a calculation ends while an edit is being written.</summary>
public sealed partial class ReaderMonthMarksTests
{
    /// <summary>
    /// The run started after the last mark and before the edit, so it has not seen the edit: whichever command of the edit it ends before, and
    /// after the last one too, the month is out of date.
    /// </summary>
    [Fact]
    public async Task A_run_that_ends_during_an_edit_does_not_hide_the_edit()
    {
        var s = await ArrangeAsync();
        var hidden = new List<int>();
        var during = 0;
        for (var command = 0; command < 20; command++)
        {
            var day = EditAt.AddDays(command);
            await EditAsync(s, s.Common, at: day);
            Assert.True(await StaleAsync(s, Mar));
            await QueueAsync(s, "Running");

            var run = new RunEnds(command, async () =>
            {
                await CalculateAsync(s, Mar, day.AddHours(1));
                await QueueAsync(s, "Succeeded");
            });
            await using (var db = new EcrDbContext(
                             new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(run).Options))
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                await WriteAsync(db, s, s.Common, CellChangeOrigins.UserEdit, day.AddHours(2), marks: true);
                during += run.Ended ? 1 : 0;
                await transaction.CommitAsync();
            }

            await run.EndAsync();
            if (!await StaleAsync(s, Mar))
            {
                hidden.Add(command);
            }
        }

        Assert.True(hidden.Count == 0, "The month looks valid when the run ended before the command: " + string.Join(", ", hidden));
        Assert.InRange(during, 5, 19); // The run ended before each command of the edit, and also after the last.
    }

    /// <summary>Ends the run before the command with this number, or when asked to.</summary>
    private sealed class RunEnds(int before, Func<Task> end) : DbCommandInterceptor
    {
        private int _next;

        public bool Ended { get; private set; }

        public async Task EndAsync()
        {
            if (!Ended)
            {
                Ended = true;
                await end();
            }
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await CountAsync();
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await CountAsync();
            return result;
        }

        private Task CountAsync() => _next++ == before ? EndAsync() : Task.CompletedTask;
    }
}
