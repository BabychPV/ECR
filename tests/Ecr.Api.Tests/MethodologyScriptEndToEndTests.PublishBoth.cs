using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// publish-both-at-once: a template version and a new methodology are published at the same moment. Each publication reads what the other
/// one has committed, so both may miss each other and the result columns stay empty.
/// </summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    public static TheoryData<bool, bool, int> TwentyBoth()
    {
        var data = new TheoryData<bool, bool, int>();
        for (var round = 1; round <= 20; round++)
        {
            data.Add(true, true, round);
            data.Add(false, true, round);
        }

        return data;
    }

    public static TheoryData<bool, int> Twenty()
    {
        var data = new TheoryData<bool, int>();
        for (var round = 1; round <= 20; round++)
        {
            data.Add(true, round);
            data.Add(false, round);
        }

        return data;
    }

    /// <summary>
    /// Whoever commits second connects the columns, once. Without the overlap (<paramref name="overlap"/> = <c>false</c>) the same steps
    /// one after the other are the control: they show that the arrangement connects at all.
    /// </summary>
    [Theory]
    [MemberData(nameof(TwentyBoth))]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "publish-both-at-once")]
    public async Task Template_and_methodology_published_at_once_connect_the_columns_once(bool templateFirst, bool overlap, int round)
    {
        Console.WriteLine($"ROUND {round}");
        var s = await ArrangeAsync(209906, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        var gate = new CommitGate();
        using var held = AppWith(gate, new LockClock());
        using var free = AppWith(new LockClock());
        var (templateApp, methodologyApp) = templateFirst ? (held, free) : (free, held);
        var u = await SignInAllAsync(methodologyApp, s).ConfigureAwait(true);
        var builder = await TemplateAuthorAsync(templateApp, s).ConfigureAwait(true);

        var m = await CreateScriptVersionAsync(u.Author, "PB").ConfigureAwait(true);
        await SaveOutputsAsync(u.Author, m, s, ["OUT_A", "OUT_B"]).ConfigureAwait(true);
        var v2 = await CloneTemplateAsync(builder, s.Document.TemplateVersionId, "2.0.0.0").ConfigureAwait(true);
        await AddCalculatedAsync(s, v2, "OUT_B").ConfigureAwait(true);

        Task Template() => PublishTemplateAsync(templateApp, builder, v2);
        Task Methodology() => PublishAsync(u.Publisher, m);
        var (first, second) = templateFirst ? ((Func<Task>)Template, (Func<Task>)Methodology) : (Methodology, Template);

        if (overlap)
        {
            gate.HoldWhen(PublishedIn(templateFirst, v2, m));
            var started = first();
            try
            {
                // The first one has decided and written, and has not committed.
                Assert.Same(gate.Reached, await Task.WhenAny(gate.Reached, started, Task.Delay(TimeSpan.FromMinutes(1))).ConfigureAwait(true));

                // The second one ends in the meantime, or waits for a lock of the first: both are allowed, the result counts.
                var other = second();
                var waited = await WaitsForLockAsync(other).ConfigureAwait(true);
                Console.WriteLine($"PUBLISH BOTH templateFirst={templateFirst}: the second publication waited for the first: {waited}");
                gate.Release();
                await other.ConfigureAwait(true);
            }
            finally
            {
                gate.Release();
            }

            await started.ConfigureAwait(true);
        }
        else
        {
            await first().ConfigureAwait(true);
            await second().ConfigureAwait(true);
        }

        await using (var db = s.Builder.CreateContext())
        {
            Assert.Equal(TemplateVersionStatus.Published, await db.TemplateVersions.Where(v => v.Id == v2).Select(v => v.Status).SingleAsync().ConfigureAwait(true));
            Assert.Equal(
                TemplateVersionStatus.Published,
                await db.MethodologyVersions.Where(v => v.Id == m.VersionId).Select(v => v.Status).SingleAsync().ConfigureAwait(true));
        }

        Assert.Equal(
            [("OUT_A", m.MethodologyId, "OUT_A", true), ("OUT_B", m.MethodologyId, "OUT_B", true)],
            (await BindingsOfVersionAsync(s, v2).ConfigureAwait(true)).Select(b => (b.Column, b.Methodology, b.Output, b.IsActive)));
    }

    /// <summary>The first publication does not end: the second one is refused, leaves nothing behind and works when it is repeated.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "publish-both-at-once")]
    public async Task A_publication_that_waited_too_long_is_refused_and_leaves_nothing_half_done(bool templateFirst)
    {
        var s = await ArrangeAsync(209907, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        var gate = new CommitGate();
        using var held = AppWith(gate);
        using var free = new EcrApiFactory(sql);
        var (templateApp, methodologyApp) = templateFirst ? (held, free) : (free, held);
        var u = await SignInAllAsync(methodologyApp, s).ConfigureAwait(true);
        var builder = await TemplateAuthorAsync(templateApp, s).ConfigureAwait(true);
        var m = await CreateScriptVersionAsync(u.Author, "PT").ConfigureAwait(true);
        await SaveOutputsAsync(u.Author, m, s, ["OUT_A", "OUT_B"]).ConfigureAwait(true);
        var v2 = await CloneTemplateAsync(builder, s.Document.TemplateVersionId, "2.0.0.0").ConfigureAwait(true);
        await AddCalculatedAsync(s, v2, "OUT_B").ConfigureAwait(true);

        gate.HoldWhen(PublishedIn(templateFirst, v2, m));
        Task started = templateFirst ? PublishTemplateAsync(templateApp, builder, v2) : PublishAsync(u.Publisher, m);
        try
        {
            Assert.Same(gate.Reached, await Task.WhenAny(gate.Reached, started, Task.Delay(TimeSpan.FromMinutes(1))).ConfigureAwait(true));

            var (status, body) = templateFirst
                ? await PublishVersionRawAsync(u.Publisher, m, "2099-01-01").ConfigureAwait(true)
                : await PublishTemplateRawAsync(builder, v2).ConfigureAwait(true);
            Assert.Equal(HttpStatusCode.Conflict, status);
            Assert.Contains("err.ECR-DOC-4091.publicationBusy", body, StringComparison.Ordinal);

            // The first one is not committed yet: whatever is seen here was left by the refused one.
            await using var db = s.Builder.CreateContext();
            Assert.Equal(TemplateVersionStatus.Draft, await db.TemplateVersions.Where(v => v.Id == v2).Select(v => v.Status).SingleAsync().ConfigureAwait(true));
            Assert.Equal(
                TemplateVersionStatus.Draft,
                await db.MethodologyVersions.Where(v => v.Id == m.VersionId).Select(v => v.Status).SingleAsync().ConfigureAwait(true));
            Assert.False(await db.CalculationBindings.AnyAsync(b => b.MethodologyId == m.MethodologyId).ConfigureAwait(true));
        }
        finally
        {
            gate.Release();
        }

        await started.ConfigureAwait(true);
        await (templateFirst ? PublishAsync(u.Publisher, m) : (Task)PublishTemplateAsync(templateApp, builder, v2)).ConfigureAwait(true);
        Assert.Equal(
            [("OUT_A", "OUT_A", true), ("OUT_B", "OUT_B", true)],
            (await BindingsOfVersionAsync(s, v2).ConfigureAwait(true)).Select(b => (b.Column, b.Output, b.IsActive)));
    }

    /// <summary>A person saves a binding of the draft while the draft is being published: one waits for the other, the column has one binding.</summary>
    [Theory]
    [MemberData(nameof(Twenty))]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "publish-both-at-once")]
    public async Task Template_published_while_a_binding_is_saved_keeps_one_binding(bool templateFirst, int round)
    {
        Console.WriteLine($"ROUND {round}");
        var s = await ArrangeAsync(209908, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        var gate = new CommitGate();
        using var held = AppWith(gate);
        using var free = new EcrApiFactory(sql);
        var (templateApp, methodologyApp) = templateFirst ? (held, free) : (free, held);
        var u = await SignInAllAsync(methodologyApp, s).ConfigureAwait(true);
        var builder = await TemplateAuthorAsync(templateApp, s).ConfigureAwait(true);
        using var editor = await SignInAsync(methodologyApp, ["Calculation.View", "Calculation.EditRule"], s, grant: null).ConfigureAwait(true);
        var m = await PublishedAsync(u, s, "PS", ["OUT_A", "OUT_B"]).ConfigureAwait(true);
        var v2 = await CloneTemplateAsync(builder, s.Document.TemplateVersionId, "2.0.0.0").ConfigureAwait(true);
        await AddCalculatedAsync(s, v2, "OUT_B").ConfigureAwait(true);
        int column;
        await using (var db = s.Builder.CreateContext())
        {
            column = await (
                    from c in db.ColumnDefs
                    join table in db.TableDefs on c.TableDefId equals table.Id
                    join sheet in db.SheetDefs on table.SheetDefId equals sheet.Id
                    where sheet.TemplateVersionId == v2 && c.Code == "OUT_B"
                    select c.Id)
                .SingleAsync().ConfigureAwait(true);
        }

        async Task BindAsync()
        {
            using var response = await editor.PutAsJsonAsync(
                new Uri($"/api/v1/methodologies/{m.MethodologyId}/bindings/{column}/OUT_B", UriKind.Relative),
                new { matchJson = "{}", isActive = true }).ConfigureAwait(false);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        }

        gate.HoldWhen(templateFirst
            ? PublishedIn(templateFirst, v2, m)
            : db => db.ChangeTracker.Entries<CalculationBinding>().Any(e => e.Entity.ColumnDefId == column));
        Task started = templateFirst ? PublishTemplateAsync(templateApp, builder, v2) : BindAsync();
        try
        {
            Assert.Same(gate.Reached, await Task.WhenAny(gate.Reached, started, Task.Delay(TimeSpan.FromMinutes(1))).ConfigureAwait(true));
            Task other = templateFirst ? BindAsync() : PublishTemplateAsync(templateApp, builder, v2);
            Assert.True(await WaitsForLockAsync(other).ConfigureAwait(true));
            gate.Release();
            await other.ConfigureAwait(true);
        }
        finally
        {
            gate.Release();
        }

        await started.ConfigureAwait(true);
        Assert.Equal(
            [("OUT_A", "OUT_A", true), ("OUT_B", "OUT_B", true)],
            (await BindingsOfVersionAsync(s, v2).ConfigureAwait(true)).Select(b => (b.Column, b.Output, b.IsActive)));
    }

    private static Func<DbContext, bool> PublishedIn(bool template, int templateVersionId, Created m)
        => db => template
            ? db.ChangeTracker.Entries<TemplateVersion>()
                .Any(e => e.Entity.Id == templateVersionId && e.Entity.Status == TemplateVersionStatus.Published)
            : db.ChangeTracker.Entries<MethodologyVersion>()
                .Any(e => e.Entity.Id == m.VersionId && e.Entity.Status == TemplateVersionStatus.Published);

    private static async Task<(HttpStatusCode Status, string Body)> PublishTemplateRawAsync(HttpClient client, int versionId)
    {
        using var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/template-versions/{versionId}/publish", UriKind.Relative), new { reason = "connect" }).ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    private EcrApiFactory AppWith(params IInterceptor[] interceptors)
        => new(sql)
        {
            ExtraServices = services => services.ConfigureDbContext<EcrDbContext>(options => options.AddInterceptors(interceptors)),
        };

    /// <summary><c>true</c> - a request of this database waits for a lock; <c>false</c> - the task ended without waiting.</summary>
    private async Task<bool> WaitsForLockAsync(Task other)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sys.dm_tran_locks WHERE request_status = 'WAIT' AND resource_database_id = DB_ID()";
        for (var attempt = 0; attempt < 600 && !other.IsCompleted; attempt++)
        {
            if ((int)(await command.ExecuteScalarAsync().ConfigureAwait(false))! > 0)
            {
                return true;
            }

            await Task.Delay(50).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>Prints how long a publication held the common lock: from the moment it was given until the commit.</summary>
    private sealed class LockClock : IDbCommandInterceptor, IDbTransactionInterceptor
    {
        private readonly ConcurrentDictionary<DbContext, (string Mode, long From)> _entered = new();

        public ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context is { } db
                && command.Parameters.Cast<DbParameter>().Any(p => p.Value is PublicationOrder.Resource))
            {
                var mode = command.Parameters.Cast<DbParameter>().Single(p => p.ParameterName.EndsWith("mode", StringComparison.Ordinal));
                _entered[db] = ((string)mode.Value!, Stopwatch.GetTimestamp());
            }

            return ValueTask.FromResult(result);
        }

        public Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (eventData.Context is { } db && _entered.TryRemove(db, out var entered))
            {
                Console.WriteLine($"PUBLICATION LOCK {entered.Mode}: held {Stopwatch.GetElapsedTime(entered.From).TotalMilliseconds:F0} ms");
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>Stops one transaction right before its commit until it is released.</summary>
    private sealed class CommitGate : DbTransactionInterceptor
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Func<DbContext, bool>? _isTheOne;

        public Task Reached => _reached.Task;

        public void HoldWhen(Func<DbContext, bool> isTheOne) => Volatile.Write(ref _isTheOne, isTheOne);

        public void Release() => _released.TrySetResult();

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _isTheOne) is { } isTheOne && eventData.Context is { } db && isTheOne(db) && _reached.TrySetResult())
            {
                await _released.Task.WaitAsync(TimeSpan.FromMinutes(2), cancellationToken).ConfigureAwait(false);
            }

            return result;
        }
    }
}
