using System.Data.Common;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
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
    /// <summary>
    /// Whoever commits second connects the columns, once. Without the overlap (<paramref name="overlap"/> = <c>false</c>) the same steps
    /// one after the other are the control: they show that the arrangement connects at all.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "publish-both-at-once")]
    public async Task Template_and_methodology_published_at_once_connect_the_columns_once(bool templateFirst, bool overlap)
    {
        var s = await ArrangeAsync(209906, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        var gate = new CommitGate();
        using var held = new EcrApiFactory(sql)
        {
            ExtraServices = services => services.ConfigureDbContext<EcrDbContext>(options => options.AddInterceptors(gate)),
        };
        using var free = new EcrApiFactory(sql);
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
            gate.HoldWhen(db => templateFirst
                ? db.ChangeTracker.Entries<TemplateVersion>().Any(e => e.Entity.Id == v2 && e.Entity.Status == TemplateVersionStatus.Published)
                : db.ChangeTracker.Entries<MethodologyVersion>()
                    .Any(e => e.Entity.Id == m.VersionId && e.Entity.Status == TemplateVersionStatus.Published));
            var started = first();
            try
            {
                // The first one has decided and written, and has not committed.
                Assert.Same(gate.Reached, await Task.WhenAny(gate.Reached, started, Task.Delay(TimeSpan.FromMinutes(1))).ConfigureAwait(true));

                // The second one ends in the meantime, or waits for a lock of the first: both are allowed, the result counts.
                var other = second();
                var waited = await Task.WhenAny(other, Task.Delay(TimeSpan.FromSeconds(20))).ConfigureAwait(true) != other;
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
