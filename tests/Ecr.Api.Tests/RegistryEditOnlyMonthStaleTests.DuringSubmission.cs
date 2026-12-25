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
    /// The save of the registry has written the moment of its change and is not committed yet: the submission begins after that moment and calculates
    /// with the old entries all the same. The sheet that reads its number is held.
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
