using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>A change of the gas composition on its page.</summary>
public sealed partial class PendingChangeNumberTests
{
    /// <summary>
    /// The density of a version of the composition is corrected, and the sheet is approved at once, or when the queue has run empty.
    /// A document of the same project that reads no composition is neither held nor recalculated.
    /// </summary>
    [Theory]
    [InlineData(Middle.Formula, true, false)]
    [InlineData(Middle.Methodology, true, false)]
    [InlineData(Middle.Formula, false, false)]
    [InlineData(Middle.Methodology, false, false)]
    [InlineData(Middle.Formula, false, true)]
    [InlineData(Middle.Methodology, false, true)]
    public async Task Gas_composition(Middle kind, bool queueFails, bool approveAfterJobs)
    {
        var (w, change) = await GasWorldAsync(kind);
        await using var db = Context();
        var other = new Document(w.Doc.ProjectId, $"DOC{Guid.NewGuid():N}"[..20], 1, DateTime.UtcNow);
        db.Documents.Add(other);
        await db.SaveChangesAsync();
        await AddInstancesAsync(db, w.Doc.TableDefId, [other.Id]);
        var held = (Reader: false, Other: false);

        await AssertApprovedNumberAsync(
            w, queueFails ? typeof(IRegistryImpactRecalculationJob) : null,
            async app =>
            {
                await change(app, 0.9m);
                held = (await HeldAsync(w.Doc.DocumentId), await HeldAsync(other.Id));
            },
            4.5m, refusalKey: approveAfterJobs ? null : "err.ECR-SUB-4221.ownRecalculationPending", approveAfterJobs: approveAfterJobs);

        Assert.Equal((true, false), held);
        Assert.False(await db.JobProgresses.AnyAsync(j => j.DocumentId == other.Id));
    }

    /// <summary>
    /// The impact page of the reference list: a reader by a template formula is listed after the change, and a real recalculation takes it
    /// off the list although it has no methodology.
    /// </summary>
    [Fact]
    public async Task Gas_composition_reader_leaves_the_list_of_affected_documents()
    {
        var (w, change) = await GasWorldAsync(Middle.Formula);
        await using var db = Context();
        using var app = WorkingHost(w.Kind);
        using var started = app.CreateClient();
        await RecalculateAsync(app, w);
        await SettledAsync(db);
        Assert.False(await ListedAsync());

        using (var stopped = FailFirstEnqueue.StoppedQueueHost(sql, plan: null))
        {
            await change(stopped, 0.9m);
        }

        var before = await ListedAsync();
        await RecalculateAsync(app, w);
        await SettledAsync(db);

        Assert.True(before);
        Assert.False(await ListedAsync());
        Assert.Equal(4.5m, await NumberAsync(db, w));

        async Task<bool> ListedAsync()
        {
            var registry = await db.RegistryDefs.Where(r => r.Code == EcrCode.Create("STREAM_CASE")).Select(r => r.Id).SingleAsync();
            return (await new RegistryImpactStore(db).ListImpactedAsync(registry, null, int.MaxValue, CancellationToken.None))
                .Any(r => r.DocumentId == w.Doc.DocumentId);
        }
    }

    /// <summary>One save has the same commands for one document that reads the composition and for ten; all ten are held.</summary>
    [Fact]
    public async Task Gas_composition_commands_of_a_save()
    {
        var (w, change) = await GasWorldAsync(Middle.Formula);
        await using var db = Context();
        using var app = FailFirstEnqueue.StoppedQueueHost(sql, plan: null);
        await change(app, 0.85m);
        var one = await CommandsAsync(0.9m);

        var others = Enumerable.Range(0, 9).Select(_ => new Document(w.Doc.ProjectId, $"DOC{Guid.NewGuid():N}"[..20], 1, DateTime.UtcNow)).ToList();
        db.Documents.AddRange(others);
        await db.SaveChangesAsync();
        var table = await db.FormulaDefs.Where(f => f.ColumnDefId == w.Read!.ColumnDefId).Select(f => f.TableDefId).SingleAsync();
        await AddInstancesAsync(db, table, [.. others.Select(d => d.Id)]);
        var ten = await CommandsAsync(0.95m);

        output.WriteLine($"commands in the transaction of one save: 1 document {one.Count}, 10 documents {ten.Count}");
        output.WriteLine(string.Join("\n", ten.Select(t => t.ReplaceLineEndings(" ")).Select(t => t[..Math.Min(140, t.Length)])));
        foreach (var other in others)
        {
            Assert.True(await HeldAsync(other.Id));
        }

        Assert.NotEmpty(one);
        Assert.Equal(one.Count, ten.Count);

        async Task<IReadOnlyCollection<string>> CommandsAsync(decimal density)
        {
            await db.RecalcOutbox.ExecuteDeleteAsync();
            var texts = new System.Collections.Concurrent.ConcurrentQueue<string>();
            using var counter = new SqlClientCommandCounter(new CommandTally(), command =>
            {
                if (command.Transaction is not null)
                {
                    texts.Enqueue(command.CommandText);
                }

                return true;
            });
            await change(app, density);
            counter.AssertObserved();
            return texts;
        }
    }

    /// <summary>The sheet was approved before the change: its number stays what was approved.</summary>
    [Fact]
    public async Task Gas_composition_changed_after_the_approval()
    {
        var (w, change) = await GasWorldAsync(Middle.Formula);
        await using var db = Context();
        var state = new ApprovalState(w.Doc.DocumentId, w.ApprovedSheetId, PeriodKeyValue);
        state.Submit(1, DateTime.UtcNow);
        state.Approve(1, DateTime.UtcNow);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();

        using var app = WorkingHost(w.Kind);
        await change(app, 0.9m);
        await DispatchAsync(app, db);
        await SettledAsync(db);

        Assert.Equal(4.5m, await CellAsync(db, w.Read!));
        Assert.Equal(4m, await NumberAsync(db, w));
    }

    /// <summary>A document whose number is 5 × the density of a version of the composition (0.8), and the change of it.</summary>
    private async Task<(World World, Func<EcrApiFactory, decimal, Task> Change)> GasWorldAsync(Middle kind)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(PeriodKeyValue, columnCount: 2, rowCount: 1);
        await using var db = Context();
        var (_, column) = await FirstCellAsync(db, doc, doc.ColumnDefIds[1]);

        // The page does not change a composition that an approved calculation has used: the other cases of this class approved one.
        // Their results go too: they would be dependents of this change.
        await db.ApprovalStates.ExecuteDeleteAsync();
        await db.CalculationRuns.Where(r => r.Status == CalculationRun.CurrentStatus)
            .ExecuteUpdateAsync(r => r.SetProperty(x => x.Status, CalculationRun.SupersededStatus));
        var editorName = await NewUserAsync(db, doc.ProjectId);
        long version;
        string stream;
        using (var app = FailFirstEnqueue.StoppedQueueHost(sql, plan: null))
        using (var editor = await SignInAsync(app, editorName))
        {
            var created = await GasAsync(app, editor.PostAsJsonAsync(Gas("streams"), new
            {
                name = $"Test stream {Guid.NewGuid():N}"[..30], number = "T-1", isOnshore = true, isSour = false, isHmb = false,
                hmbDoc = (string?)null, group = 1, hidden = false,
            }));
            var id = created.GetProperty("stream").GetProperty("id").GetInt64();
            stream = await db.RegistryEntries.Where(e => e.Id == id).Select(e => e.Code).SingleAsync();
            var added = await GasAsync(app, editor.PostAsJsonAsync(Gas($"streams/{id}/versions"), Version(0.8m)));
            version = added.GetProperty("stream").GetProperty("cases")[0].GetProperty("versions")[0].GetProperty("id").GetInt64();
        }

        var registries = await db.RegistryDefs.AsNoTracking()
            .Where(r => r.Code == EcrCode.Create("STREAM") || r.Code == EcrCode.Create("STREAM_CASE")).Select(r => r.Id).ToArrayAsync();
        Assert.Equal(2, registries.Length);
        var world = await FinishAsync(
            doc, kind,
            _ => $"5 * REGFIELD(REGFIND('STREAM_CASE', REGFIND('STREAM', '{stream}'), 'Case A'), 'DENSITY_OP')",
            $"row.{column} * REGFIELD(REGFIND(\"STREAM_CASE\", REGFIND(\"STREAM\", \"{stream}\"), \"Case A\"), \"DENSITY_OP\")",
            4m, registries);
        return (world, async (app, density) =>
        {
            using var editor = await SignInAsync(app, world.UserName);
            var changed = await GasAsync(app, editor.PutAsJsonAsync(Gas($"versions/{version}"), Version(density)));
            output.WriteLine($"answer of the page: {changed.GetRawText()}");
        });

        static object Version(decimal density) => new
        {
            caseName = "Case A",
            validFrom = "2026-01-01",
            temperatureC = 20m,
            densityOp = density,
            mwHysys = (decimal?)null,
            z = (decimal?)null,
            components = new[] { new { code = "Methane", molPct = 100m } },
            acceptSumDeviation = false,
        };
    }

    /// <summary>An instance of the table in January for each document.</summary>
    private async Task AddInstancesAsync(EcrDbContext db, int tableDefId, IReadOnlyList<long> documentIds)
    {
        var first = await new BulkCellLoader(sql.ConnectionString, 1000)
            .ReserveIdsAsync("doc.TableInstanceSeq", documentIds.Count, CancellationToken.None);
        db.TableInstances.AddRange(documentIds.Select((id, n) => new TableInstance(January, first + n, id, tableDefId, DateTime.UtcNow)));
        await db.SaveChangesAsync();
    }

    /// <summary>Whether submit and approval of the document are refused because of a waiting recalculation.</summary>
    private async Task<bool> HeldAsync(long documentId)
    {
        await using var db = Context();
        return await Ecr.Application.Workflow.SourceCascadePendingCheck.FindAsync(
            new Ecr.Infrastructure.Jobs.SourceCascadePendingGate(db), documentId, PeriodKeyValue, "Approve", CancellationToken.None) is not null;
    }

    private static async Task<(string Row, string Column)> FirstCellAsync(EcrDbContext db, TestDocument doc, int columnId)
    {
        db.CellValues.Add(new CellValue(
            new CellAddress(January, doc.RowIds[0], columnId), doc.TableDefId, new CellValueData { ValueNumeric = 5m }));
        await db.SaveChangesAsync();
        var row = await db.TableRows.Where(r => r.PeriodKeyValue == PeriodKeyValue && r.Id == doc.RowIds[0]).Select(r => r.RowKeyValue).SingleAsync();
        return (row, await ColumnCodeAsync(db, columnId));
    }

    private static Uri Gas(string path) => new($"/api/v1/gas-composition/{path}", UriKind.Relative);

    private static async Task<JsonElement> GasAsync(EcrApiFactory app, Task<HttpResponseMessage> call)
    {
        using var response = await call;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        return JsonDocument.Parse(body).RootElement;
    }
}
