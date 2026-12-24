// tests/Ecr.Infrastructure.Tests/Integration/IntegrationCellBatchTests.LockTime.cs
using System.Diagnostics;
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Infrastructure.Tests.Integration;

/// <summary>
/// The merged write of a collection holds the sheets of all its documents until it commits: how long that is, and how long a person who
/// saves, or submits, in one of these sheets at that moment waits and what the answer is.
/// </summary>
public sealed partial class IntegrationCellBatchTests
{
    /// <summary>One size of a batch, medians of <see cref="Repeats"/> writes; milliseconds.</summary>
    private sealed record LockTime(int Documents, int Cells, long Held, long Alone, long SameRow, long OtherRow, long Submit, string Answers)
    {
        public override string ToString() => string.Create(
            CultureInfo.InvariantCulture,
            $"{Documents} documents x {Cells} cells: locks held {Held} ms; save alone {Alone} ms, same row {SameRow} ms, other row {OtherRow} ms, submit lock {Submit} ms; {Answers}");
    }

    private const int Repeats = 3;

    /// <summary>
    /// The largest batches the collection writes, few cells in many documents and many cells in few. With 1,000 documents or 20,000 cells
    /// the locks were held for 9.8 s (GitHub runner, SQL Server 2019), and so long a person waited; now it is a few tenths of a second.
    /// </summary>
    /// <remarks>
    /// The ceiling is far above the measured time, because a runner shares its processor, and far below the old one. A save in the very row
    /// that is written gets the version conflict as before, also next to a write of one document; another row does not wait at all.
    /// </remarks>
    [Fact]
    [Trait("Requirement", "perf-cascade-enqueue-list")]
    public async Task The_merged_write_does_not_keep_people_waiting()
    {
        var results = await MeasureLocksAsync(
            (MaterializeCollectedDataJob.WriteBatchSize, MaterializeCollectedDataJob.MaxCellsPerBatch / MaterializeCollectedDataJob.WriteBatchSize),
            (MaterializeCollectedDataJob.MaxCellsPerBatch / 20, 20));

        Assert.Fail("\n" + string.Join("\n", results));
        Assert.All(results, r => Assert.True(Math.Max(r.Held, Math.Max(r.SameRow, r.Submit)) <= 3_000, r.ToString()));
        Assert.All(results, r => Assert.Contains("other row done, submit lock done", r.Answers, StringComparison.Ordinal));
    }

    private static readonly AsyncLocal<LockProbe?> Probe = new();

    /// <summary>Marks the moments of the write under test: the first sheet lock, and the first cells written (the rows are locked by then).</summary>
    private sealed class LockProbe
    {
        public Stopwatch Held { get; } = new();

        public TaskCompletionSource RowsLocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Command(string text)
        {
            if (!Held.IsRunning && text.Contains("sp_getapplock", StringComparison.Ordinal))
            {
                Held.Start();
            }

            if (text.Contains("MERGE doc.CellValue", StringComparison.Ordinal))
            {
                RowsLocked.TrySetResult();
            }
        }
    }

    private async Task<List<LockTime>> MeasureLocksAsync(params (int Documents, int Cells)[] sizes)
    {
        var world = await ArrangeProjectAsync(sizes.Max(s => s.Documents), sizes.Max(s => s.Cells));
        using var counter = new SqlClientCommandCounter(new CommandTally(), command =>
        {
            Probe.Value?.Command(command.CommandText);
            return false;
        });
        await using var provider = BuildProvider(databaseQueue: true);
        try
        {
            var value = 100m;
            _ = await WriteWithOthersAsync(provider, world, documents: 10, cells: 2, value++);   // compiles the queries

            var results = new List<LockTime>();
            foreach (var (documents, cells) in sizes)
            {
                var runs = new List<LockTime>();
                for (var i = 0; i < Repeats; i++)
                {
                    runs.Add(await WriteWithOthersAsync(provider, world, documents, cells, value++));
                }

                long Median(Func<LockTime, long> of) => runs.Select(of).Order().ElementAt(Repeats / 2);
                results.Add(new LockTime(
                    documents, cells, Median(r => r.Held), Median(r => r.Alone), Median(r => r.SameRow), Median(r => r.OtherRow), Median(r => r.Submit),
                    string.Join(" / ", runs.Select(r => r.Answers).Distinct())));
            }

            return results;
        }
        finally
        {
            await ExecuteAsync(
                $"DELETE FROM itg.JobProgress WHERE DocumentId IN (SELECT Id FROM doc.Document WHERE ProjectId = {world.Chain.ProjectId});");
            await RevokeAsync(world.RoleId);
        }
    }

    /// <summary>One merged write, and three people in three of its documents as soon as its rows are locked.</summary>
    private async Task<LockTime> WriteWithOthersAsync(ServiceProvider provider, LockWorld world, int documents, int cells, decimal value)
    {
        var instances = world.Instances.Take(documents).ToList();
        var (sameRow, otherRow, submitted) = (instances[documents / 4], instances[documents / 2], instances[documents * 3 / 4]);

        // What the person sees before the write: the version of the row goes with the save.
        var versions = new Dictionary<long, IReadOnlyList<RowSnapshotOf>>();
        foreach (var instance in new[] { sameRow, otherRow })
        {
            versions[instance.Id] = await RowsAsync(provider, world, instance.Id);
        }

        var alone = await SaveAsync(provider, world, world.Spare, (await RowsAsync(provider, world, world.Spare.Id))[1], value);

        var probe = new LockProbe();
        var write = Task.Run(async () =>
        {
            Probe.Value = probe;
            await using var scope = provider.CreateAsyncScope();
            using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None);
            var outcomes = await scope.ServiceProvider.GetRequiredService<ICellPatcher>().ApplyIntegrationBatchAsync(
                [
                    .. instances.Select(i => new IntegrationInstanceWrite(
                        i.DocumentId, i.Id, world.Chain.PeriodKey,
                        [.. world.Chain.ColumnDefIds.Skip(1).Take(cells).Select(c => new IntegrationCellValue(world.RowKeys[0], c, value))])),
                ],
                CancellationToken.None);
            probe.Held.Stop();
            return outcomes;
        });
        await Task.WhenAny(probe.RowsLocked.Task, write);
        var people = await Task.WhenAll(
            SaveAsync(provider, world, sameRow, versions[sameRow.Id][0], value),
            SaveAsync(provider, world, otherRow, versions[otherRow.Id][1], value),
            SubmitLockAsync(provider, world, submitted));

        var outcomes = await write;
        Assert.All(outcomes, o => Assert.True(o.Written?.Applied == cells, $"{o.Written?.Applied} of {cells}; {o.Refusal?.Message}"));
        return new LockTime(
            documents, cells, probe.Held.ElapsedMilliseconds, alone.Ms, people[0].Ms, people[1].Ms, people[2].Ms,
            $"alone {alone.Answer}, same row {people[0].Answer}, other row {people[1].Answer}, submit lock {people[2].Answer}");
    }

    /// <summary>A person saves the column no source writes, in one row.</summary>
    private static async Task<(long Ms, string Answer)> SaveAsync(
        ServiceProvider provider, LockWorld world, LockInstance instance, RowSnapshotOf row, decimal value)
    {
        await using var scope = provider.CreateAsyncScope();
        using var author = scope.ServiceProvider.GetRequiredService<JobActorScope>()
            .Enter(new JobActor(world.HumanId, "human", "en", [], Guid.NewGuid().ToString("N")));
        var handler = scope.ServiceProvider.GetRequiredService<PatchCellsHandler>();
        return await TimedAsync(() => handler.HandleAsync(
            new PatchCellsRequest(
                instance.Id, world.Chain.PeriodKey.Value, CellChangeOrigins.UserEdit,
                [new PatchRow(row.RowKey, row.Version, [new PatchCell(world.HumanColumn, value)])]),
            CancellationToken.None));
    }

    /// <summary>The exclusive lock of a sheet that a submission takes.</summary>
    private static async Task<(long Ms, string Answer)> SubmitLockAsync(ServiceProvider provider, LockWorld world, LockInstance instance)
    {
        await using var scope = provider.CreateAsyncScope();
        var unit = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var gate = scope.ServiceProvider.GetRequiredService<ISheetEditGate>();
        return await TimedAsync(() => unit.ExecuteInTransactionAsync(
            ct => gate.EnterSubmitAsync(instance.DocumentId, world.Chain.SheetDefId, world.Chain.PeriodKey, ct), CancellationToken.None));
    }

    private static async Task<(long Ms, string Answer)> TimedAsync(Func<Task> action)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            await action();
            return (clock.ElapsedMilliseconds, "done");
        }
        catch (EcrException ex)
        {
            return (clock.ElapsedMilliseconds, ex.ErrorCode);
        }
    }

    private sealed record RowSnapshotOf(string RowKey, string Version);

    private static async Task<IReadOnlyList<RowSnapshotOf>> RowsAsync(ServiceProvider provider, LockWorld world, long instanceId)
    {
        await using var scope = provider.CreateAsyncScope();
        var rows = await scope.ServiceProvider.GetRequiredService<IRowStore>().GetRowsAsync(instanceId, world.Chain.PeriodKey, CancellationToken.None);
        return [.. world.RowKeys.Select(key => new RowSnapshotOf(key, rows.Single(r => r.RowKey == key).RowVersion))];
    }

    private sealed record LockInstance(long Id, long DocumentId);

    private sealed record LockWorld(
        TestDocument Chain, IReadOnlyList<string> RowKeys, string HumanColumn, int HumanId, int RoleId, IReadOnlyList<LockInstance> Instances,
        LockInstance Spare);

    /// <summary>One project with many documents of one template: two rows, the columns of the source and one more for the person.</summary>
    private async Task<LockWorld> ArrangeProjectAsync(int documents, int cells)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        await using var db = builder.CreateContext();
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
        var chain = await builder.BuildAsync(columnCount: cells + 2, rowCount: 2);   // the first column is a text
        var period = await db.Periods.SingleAsync(p => p.ProjectId == chain.ProjectId && p.PeriodKeyValue == chain.PeriodKey.Value);
        period.TransitionTo(PeriodState.Open, Now);

        var role = new Role(
            EcrCode.Create($"BLCK{Guid.NewGuid():N}"[..16]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Merged write, person (test)" }));
        db.Roles.Add(role);
        var human = new User($"hlck_{Guid.NewGuid():N}"[..20], "Test human", AuthProvider.Local);
        human.SetPassword("not-a-real-hash");
        db.Users.Add(human);
        await db.SaveChangesAsync(CancellationToken.None);
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, human.Id, principalSid: null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, chain.ProjectId, GrantLevel.Write));
        await db.SaveChangesAsync(CancellationToken.None);

        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var firstInstance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", documents, CancellationToken.None);
        var firstRow = await loader.ReserveIdsAsync("doc.TableRowSeq", documents * 2, CancellationToken.None);
        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            SELECT d.ProjectId, CONCAT(@prefix, N'_', n.i), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d
             CROSS JOIN (SELECT TOP (@count) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS n
             WHERE d.Id = @doc;

            WITH docs AS (
                SELECT Id, ROW_NUMBER() OVER (ORDER BY Id) - 1 AS k FROM doc.Document WHERE ProjectId = @project AND BusinessKey LIKE @prefix + N'[_]%')
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT @pk, @firstInstance + k, Id, @tableDef, SYSUTCDATETIME(), SYSUTCDATETIME() FROM docs;

            INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, ModifiedAt)
            SELECT @pk, @firstRow + ((t.Id - @firstInstance) * 2) + ROW_NUMBER() OVER (PARTITION BY t.Id ORDER BY r.Ordinal) - 1, t.Id, r.RowKey, r.RowDefId,
                   r.Ordinal, SYSUTCDATETIME()
              FROM doc.TableInstance AS t
             CROSS JOIN doc.TableRow AS r
             WHERE t.PeriodKey = @pk AND t.Id BETWEEN @firstInstance AND @firstInstance + @count - 1
               AND r.PeriodKey = @pk AND r.TableInstanceId = @chainInstance;
            """,
            new SqlParameter("@prefix", $"L{Guid.NewGuid():N}"[..9]),
            new SqlParameter("@count", documents),
            new SqlParameter("@doc", chain.DocumentId),
            new SqlParameter("@project", chain.ProjectId),
            new SqlParameter("@pk", chain.PeriodKey.Value),
            new SqlParameter("@firstInstance", firstInstance),
            new SqlParameter("@firstRow", firstRow),
            new SqlParameter("@tableDef", chain.TableDefId),
            new SqlParameter("@chainInstance", chain.TableInstanceId));

        var rowKeys = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == chain.PeriodKey.Value && r.TableInstanceId == chain.TableInstanceId)
            .OrderBy(r => r.Id).Select(r => r.RowKey).ToListAsync();
        var column = chain.ColumnDefIds[^1];
        var instances = await db.TableInstances.AsNoTracking()
            .Where(i => i.PeriodKeyValue == chain.PeriodKey.Value && i.Id >= firstInstance && i.Id < firstInstance + documents)
            .OrderBy(i => i.Id).Select(i => new LockInstance(i.Id, i.DocumentId)).ToListAsync();
        Assert.Equal(documents, instances.Count);
        return new LockWorld(
            chain, [.. rowKeys.Select(k => k.Value)], await db.ColumnDefs.Where(c => c.Id == column).Select(c => c.Code).SingleAsync(),
            human.Id, role.Id, instances, new LockInstance(chain.TableInstanceId, chain.DocumentId));
    }
}
