// tests/Ecr.Api.Tests/RegistryEditOnlyMonthStaleTests.DuringSubmission.cs
using System.Data.Common;
using System.Net;
using System.Reflection;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>The registry changes while the sheet that reads it is being submitted.</summary>
public sealed partial class RegistryEditOnlyMonthStaleTests
{
    /// <summary>
    /// The formulas of the first sheet are calculated, then the registry changes, then the submission is stored: the submission is later than the
    /// change, but its number is not. The sheet that reads it is held.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-submission-moment")]
    public async Task A_registry_changed_during_the_submission_leaves_the_number_old()
    {
        var s = await ArrangeAsync(rowCount: 1).ConfigureAwait(true);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
        var changes = 0;
        using var app = new EcrApiFactory(sql)
        {
            LayoutRegistry = EmptyLayoutRegistry.Instance,
            ExtraServices = services =>
            {
                var registered = services.Last(d => d.ServiceType == typeof(IWorkflowStore));
                services.Remove(registered);
                services.AddScoped(sp => BeforeTheStateOfASubmission.Wrap(
                    (IWorkflowStore)ActivatorUtilities.CreateInstance(sp, registered.ImplementationType!),
                    async () =>
                    {
                        if (Interlocked.Increment(ref changes) == 1)
                        {
                            await AddEntryAsync(s, "E2").ConfigureAwait(false);
                            await BumpRegistryAsync(s).ConfigureAwait(false);
                        }
                    }));
            },
        };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        using var submitter = await SignInAsync(app, await PersonAsync(s, GrantLevel.Submit).ConfigureAwait(true)).ConfigureAwait(true);
        await PublishReaderAsync(app, author, s, b).ConfigureAwait(true);
        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
        await ExpectOutAsync(app, s, b, OutWithOneEntry).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        Assert.Equal(0, changes);

        _ = await ExpectAsync(app, HttpStatusCode.NoContent, SubmitAsync(submitter, s, s.Document.SheetDefId)).ConfigureAwait(true);
        Assert.Equal(1, changes);
        await MarkRegistryMonthsAsync(s).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);

        var refusal = await ExpectAsync(app, HttpStatusCode.UnprocessableEntity, SubmitAsync(submitter, s, b.SheetDefId)).ConfigureAwait(true);
        Assert.Contains("ECR-SUB-4221", refusal, StringComparison.Ordinal);
    }

    /// <summary>
    /// The save of the registry has written the moment of its change and is not committed yet, for longer than the submission waits: the submission begins
    /// after that moment and calculates with the old entries all the same. The sheet that reads its number is held.
    /// </summary>
    /// <remarks>Mutation: the submission takes its moment without asking whether a registry is being saved - the reader is submitted.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-submission-moment")]
    public async Task A_registry_save_that_is_not_committed_yet_leaves_the_number_old()
    {
        var s = await ArrangeAsync(rowCount: 1).ConfigureAwait(true);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        using var submitter = await SignInAsync(app, await PersonAsync(s, GrantLevel.Submit).ConfigureAwait(true)).ConfigureAwait(true);
        await PublishReaderAsync(app, author, s, b).ConfigureAwait(true);
        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
        await ExpectOutAsync(app, s, b, OutWithOneEntry).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);

        await AddEntryAsync(s, "E2", async () => await ExpectAsync(app, HttpStatusCode.NoContent, SubmitAsync(submitter, s, s.Document.SheetDefId)).ConfigureAwait(false))
            .ConfigureAwait(true);
        await MarkRegistryMonthsAsync(s).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);

        var refusal = await ExpectAsync(app, HttpStatusCode.UnprocessableEntity, SubmitAsync(submitter, s, b.SheetDefId)).ConfigureAwait(true);
        Assert.Contains("ECR-SUB-4221", refusal, StringComparison.Ordinal);
    }

    /// <summary>
    /// The save ends while the submission waits for it: the number is calculated with the new entry, and the sheet that reads it is submitted. Whoever waits
    /// has no lock of a row and none of a document, so nobody waits for the submission meanwhile.
    /// </summary>
    /// <remarks>Mutation: the submission doesn't wait - it contains no change, and the reader is held.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-submission-moment")]
    public async Task A_registry_save_that_ends_while_the_submission_waits_is_in_its_number()
    {
        var s = await ArrangeAsync(rowCount: 1).ConfigureAwait(true);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        using var submitter = await SignInAsync(app, await PersonAsync(s, GrantLevel.Submit).ConfigureAwait(true)).ConfigureAwait(true);
        await PublishReaderAsync(app, author, s, b).ConfigureAwait(true);
        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
        await ExpectOutAsync(app, s, b, OutWithOneEntry).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);

        Task<HttpResponseMessage>? submission = null;
        await AddEntryAsync(
            s,
            "E2",
            async () =>
            {
                submission = SubmitAsync(submitter, s, s.Document.SheetDefId);
                Assert.Equal(0, await LocksOfWhoWaitsForARegistryAsync(s, submission).ConfigureAwait(false));
            }).ConfigureAwait(true);
        _ = await ExpectAsync(app, HttpStatusCode.NoContent, submission!).ConfigureAwait(true);
        await MarkRegistryMonthsAsync(s).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);

        _ = await ExpectAsync(app, HttpStatusCode.NoContent, SubmitAsync(submitter, s, b.SheetDefId)).ConfigureAwait(true);
        Assert.Equal(OutWithTwoEntries, await OutAsync(s, b).ConfigureAwait(true));
    }

    /// <summary>Waits until the call waits for a row of <c>cfg.RegistryDef</c>; then how many locks of rows and applications its session has.</summary>
    private static async Task<int> LocksOfWhoWaitsForARegistryAsync(Scenario s, Task call)
    {
        await using var db = s.Builder.CreateContext();
        while (true)
        {
            var locks = await db.Database.SqlQueryRaw<int>(
                """
                SELECT (SELECT COUNT(*) FROM sys.dm_tran_locks AS h
                        WHERE h.request_session_id = w.request_session_id AND h.request_status = 'GRANT'
                          AND h.resource_type IN ('KEY', 'RID', 'APPLICATION')) AS Value
                FROM sys.dm_tran_locks AS w
                JOIN sys.partitions AS p ON p.hobt_id = w.resource_associated_entity_id
                WHERE w.resource_database_id = DB_ID() AND w.request_status = 'WAIT' AND w.resource_type = 'KEY'
                  AND p.object_id = OBJECT_ID('cfg.RegistryDef')
                """).ToListAsync().ConfigureAwait(false);
            if (locks.Count > 0)
            {
                return locks.Max();
            }

            Assert.False(call.IsCompleted, "the submission did not wait for the save of the registry");
            await Task.Delay(20).ConfigureAwait(false);
        }
    }

    /// <summary>Saves an entry as the program does; <paramref name="beforeCommit"/> runs when all is written, the moment of the change too.</summary>
    private async Task AddEntryAsync(Scenario s, string code, Func<Task> beforeCommit)
    {
        await using var db = sql.CreateContext(new BeforeCommit(beforeCommit));
        db.RegistryEntries.Add(new RegistryEntry(s.RegistryId, EcrCode.Create(code), Name(code), 1, DateTime.UtcNow));
        (await db.RegistryDefs.SingleAsync(r => r.Id == s.RegistryId).ConfigureAwait(false)).BumpDataRevision();
        _ = await new UnitOfWork(db).SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private sealed class BeforeCommit(Func<Task> hook) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            await hook().ConfigureAwait(false);
            return result;
        }
    }
}

/// <summary>The real store; the hook runs when a decision asks for the state row of a sheet: in a submission, after its calculation.</summary>
#pragma warning disable CA1852 // DispatchProxy derives from it at run time.
internal class BeforeTheStateOfASubmission : DispatchProxy
#pragma warning restore CA1852
{
    private IWorkflowStore _inner = null!;
    private Func<Task> _hook = null!;

    public static IWorkflowStore Wrap(IWorkflowStore inner, Func<Task> hook)
    {
        var proxy = Create<IWorkflowStore, BeforeTheStateOfASubmission>();
        var self = (BeforeTheStateOfASubmission)(object)proxy;
        self._inner = inner;
        self._hook = hook;
        return proxy;
    }

    /// <inheritdoc />
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        return targetMethod.Name == nameof(IWorkflowStore.GetOrCreateAsync)
            ? AfterHookAsync(targetMethod, args)
            : targetMethod.Invoke(_inner, args);
    }

    private async Task<ApprovalState> AfterHookAsync(MethodInfo method, object?[]? args)
    {
        await _hook().ConfigureAwait(false);
        return await ((Task<ApprovalState>)method.Invoke(_inner, args)!).ConfigureAwait(false);
    }
}
