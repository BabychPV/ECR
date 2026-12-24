using Ecr.Application.Calculations;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-binding-change-marks-months: what one changed binding costs everybody who asks about ONE document - the results panels, the Issues
/// list, the check before submission, the status chip.
/// </summary>
public sealed partial class DocumentStaleResultsStoreTests
{
    /// <summary>
    /// ⛔ Pages, with foreign documents that HAVE instances of the same table in the same year: the marks start from the changes, and
    /// without the document in the seek every question reads the instances of all documents of the year, for good after the first change.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    [Trait("AC", "AC-P")]
    public async Task Question_about_one_document_does_not_cost_more_with_more_documents()
    {
        const int period = 203409;
        _ = 0;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(periodKey: period, ct: CancellationToken.None);
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(connection).Options);
        db.Database.SetCommandTimeout(120);
        await CalculatedMonthAsync(db, chain, period, documents: 1, oldRuns: 0);
        var version = await BoundVersionAsync(db, chain, OutputWithResults);
        await BindingRecordAsync(db, chain, version.BindingId, CalculationBindingChange.UpdatePublished, Now.AddHours(7));
        try
        {
            await ForeignInstancesAsync(1);
            var few = await PagesAsync();
            await ForeignInstancesAsync(3_000);
            var many = await PagesAsync();

            var red = few.Keys.Select(k => $"{k}: {few[k]} -> {many[k]} pages").ToList();
            var capture = new TextCapture("BindingChangedAt");
            await using (var context = CapturingContext(capture))
            {
                await new MethodologyStore(context).GetCalculationFreshnessAsync(chain.DocumentId, period, null, CancellationToken.None);
            }

            red.Add("PLAN " + InstancesOf(await ActualPlanAsync(Assert.Single(capture.Commands))));
            Assert.True(red.Count == 0, "With 3,000 documents instead of one: " + string.Join("; ", red));
        }
        finally
        {
            await db.Database.ExecuteSqlAsync($"""
                DELETE t FROM doc.TableInstance AS t JOIN doc.Document AS d ON d.Id = t.DocumentId
                 WHERE d.ProjectId = {chain.ProjectId} AND d.BusinessKey LIKE N'BC-%';
                DELETE FROM doc.Document WHERE ProjectId = {chain.ProjectId} AND BusinessKey LIKE N'BC-%';
                """);
        }

        // Documents of the same project with the table in all twelve months, never calculated.
        async Task ForeignInstancesAsync(int documents)
        {
            await db.Database.ExecuteSqlAsync($"""
                WITH n AS (SELECT TOP ({documents}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b)
                INSERT INTO doc.Document (ProjectId, BusinessKey, CreatedByUserId, CreatedAt, ModifiedByUserId, ModifiedAt)
                SELECT {chain.ProjectId}, CONCAT(N'BC-', {documents}, N'-', n.n), 1, {Now}, 1, {Now} FROM n;
                INSERT INTO doc.TableInstance (Id, DocumentId, TableDefId, PeriodKey, CreatedAt, ModifiedAt)
                SELECT -(d.Id * 100 + m.n), d.Id, {chain.TableDefId}, {period / 100 * 100} + m.n, {Now}, {Now}
                  FROM doc.Document AS d
                 CROSS JOIN (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12)) AS m (n)
                 WHERE d.ProjectId = {chain.ProjectId} AND d.BusinessKey LIKE CONCAT(N'BC-', {documents}, N'-%');
                """);
            await RefreshMarkStatisticsAsync(db);
        }

        async Task<Dictionary<string, long>> PagesAsync()
        {
            var store = new MethodologyStore(db);
            var months = Enumerable.Range(1, 12).Select(m => (period / 100 * 100) + m).ToList();
            var questions = new Dictionary<string, Func<Task<bool>>>
            {
                ["results panels"] = async () => (await store.GetCalculationFreshnessAsync(chain.DocumentId, period, null, CancellationToken.None)).IsStale,
                ["twelve months"] = async () => (await store.GetCalculationFreshnessManyAsync(chain.DocumentId, months, null, CancellationToken.None))[period].IsStale,
                ["status chip"] = async () => await StaleResultsByIdsQuery.Documents(db, period, [chain.DocumentId]).AnyAsync(),
            };
            var pages = new Dictionary<string, long>();
            foreach (var (name, ask) in questions)
            {
                // The first two answers compile and load the statistics.
                Assert.True(await ask() && await ask(), $"{name}: the changed binding marks the month");
                var start = await ReadAsync();
                _ = await ask();
                pages.Add(name, await ReadAsync() - start);
            }

            return pages;
        }

        static string InstancesOf(string plan)
        {
            System.Xml.Linq.XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
            return string.Join(" | ", System.Xml.Linq.XDocument.Parse(plan).Descendants(ns + "RelOp")
                .Where(op => op.Elements().Elements(ns + "Object").Any(o => (string?)o.Attribute("Table") is "[TableInstance]" or "[Document]" or "[StructureChange]"))
                .Select(op => $"{(string?)op.Attribute("PhysicalOp")} {(string?)op.Elements().Elements(ns + "Object").First().Attribute("Index")} rows "
                    + op.Elements(ns + "RunTimeInformation").Elements(ns + "RunTimeCountersPerThread").Sum(t => long.Parse((string?)t.Attribute("ActualRowsRead") ?? "0", System.Globalization.CultureInfo.InvariantCulture))
                    + " pages " + op.Elements(ns + "RunTimeInformation").Elements(ns + "RunTimeCountersPerThread").Sum(t => long.Parse((string?)t.Attribute("ActualLogicalReads") ?? "0", System.Globalization.CultureInfo.InvariantCulture))));
        }

        async Task<long> ReadAsync()
            => await db.Database.SqlQuery<long>($"SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();
    }
}
