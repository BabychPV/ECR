#pragma warning disable
// TEMP, never merged
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

public sealed partial class SourceEmptyMonthsTests
{
    private sealed class Marks(List<(string Text, long At)> log) : DbCommandInterceptor
    {
        public static async Task<long> PagesAsync(DbConnection c)
        {
            await using var q = c.CreateCommand();
            q.CommandText = "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id=@@SPID";
            return Convert.ToInt64(await q.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            log.Add((command.CommandText, await PagesAsync(command.Connection!)));
            return result;
        }
    }

    [Fact]
    public async Task ZZ_Price_of_the_page()
    {
        var o = new StringBuilder("PRICE\n");
        var w = await ArrangeAsync(new Options { H2S = 1m });
        await SaveOwnCheckAsync(w);
        await CopyLandAsync(w, 60);
        await PageAsync("checks fresh");
        await SetSourceAsync(w, 0m);
        await PageAsync("checks old");
        Assert.Fail(o.ToString());

        async Task PageAsync(string label)
        {
            var cache = new SourceDocumentCompositionCache();
            foreach (var (recount, kept) in new[] { (false, false), (true, false), (true, true) })
            {
                foreach (var size in new[] { 1, 10, 50 })
                {
                    var log = new List<(string Text, long At)>();
                    await using var db = sql.CreateContext(new Marks(log));
                    await db.Database.OpenConnectionAsync();
                    var c = db.Database.GetDbConnection();
                    var project = w.World.Land.ProjectId;
                    var graph = w.Graph(db);
                    await graph.GetAsync(CancellationToken.None);
                    var counting = recount
                        ? new SourceNotesRecount(db, graph, new SourceEmptyMonths(db, graph, Results(), kept ? cache : null))
                        : null;
                    var (low, exact, end) = (long.MaxValue, 0, 0L);
                    for (var i = 0; i < 4; i++)
                    {
                        var before = await Marks.PagesAsync(c);
                        log.Clear();
                        var page = await new DocumentStore(db, graph: graph, recount: counting).ListAsync(
                            project, new PeriodKeyFilter(March), new DocumentListFilter(null, null),
                            new CursorRequest(size, Cursor.Encode(w.World.Land.DocumentId - 1)), [project], CancellationToken.None);
                        end = await Marks.PagesAsync(c);
                        exact = page.Items.Count(x => x.WarningCount == 1 && x.IssuesAtLeast != true);
                        low = Math.Min(low, end - before);
                    }

                    o.Append(CultureInfo.InvariantCulture, $"== {label} | recount {recount} | composition kept {kept} | {size} documents | commands {log.Count} | pages {low} | counted exactly with 1 {exact}\n");
                    if (size == 50)
                    {
                        for (var i = 0; i < log.Count; i++)
                        {
                            var text = Regex.Replace(log[i].Text, @"\s+", " ");
                            o.Append(CultureInfo.InvariantCulture, $"{(i + 1 < log.Count ? log[i + 1].At : end) - log[i].At} | {text[..Math.Min(140, text.Length)]}\n");
                        }
                    }
                }
            }
        }
    }
}
