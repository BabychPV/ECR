// tests/Ecr.Api.Tests/CrossSheetFormulaRecalculationTests.ApprovedMeanwhile.cs
using System.Net;
using System.Reflection;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class CrossSheetFormulaRecalculationTests
{
    /// <summary>
    /// F243: sheet C is being submitted, and it was calculated with a new sum in sheet B. Before the numbers are written, B is approved with the old sum.
    /// The answer says that another sheet was approved meanwhile, that nothing was saved, and what to do; the same submission goes through then.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F243")]
    public async Task A_submission_refused_because_another_sheet_was_approved_says_so_and_goes_through_the_second_time()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var ofHeader = await AddHeaderFieldAsync(s, value: 3m).ConfigureAwait(true);
        var c = await AddSheetCAsync(s).ConfigureAwait(true);
        await AddSumRelationAsync(s).ConfigureAwait(true);
        int sheetB;
        await using (var db = s.Builder.CreateContext())
        {
            sheetB = await db.TableDefs.Where(t => t.Id == s.TableBId).Select(t => t.SheetDefId).SingleAsync().ConfigureAwait(true);
        }

        var step = new SheetLockStep(sheetB);
        using var app = new EcrApiFactory(sql) { ExtraServices = services => StepAtSheetLock.Register(services, step) };
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        await CalculateSumReadByCAsync(app, client, s, c, ofHeader.Id).ConfigureAwait(true);

        // The numbers are there before the job of the edit has ended, and while it is open the submission is refused for that (ownRecalculationPending).
        await DocumentRecalculationWait.UntilSettledAsync(app, s.Document.DocumentId, s.PeriodKey).ConfigureAwait(true);
        await ChangeInputUnseenAsync(s, from: 10m, to: 20m).ConfigureAwait(true);

        step.Arm(() => ApproveSheetBAsync(s));
        var (status, body) = await SubmitAsync(client, s, c.SheetDefId).ConfigureAwait(true);

        Assert.True(step.Fired, $"Sheet B was not approved during the submission: {(int)status} {body}");
        Assert.True(status == HttpStatusCode.Conflict, $"The submission: {(int)status} {body}\n{app.ErrorsText}");
        Assert.Equal("err.ECR-CALC-0409.sheetsChangedMeanwhile", MessageKey(body));
        Assert.False(JsonDocument.Parse(body).RootElement.TryGetProperty("sheetDefId", out _), body);
        Assert.False(JsonDocument.Parse(body).RootElement.TryGetProperty("periodKey", out _), body);
        Assert.Contains(
            "Nothing was saved", JsonDocument.Parse(body).RootElement.GetProperty("detail").GetString(), StringComparison.Ordinal);
        await ExpectSheetBAsync(app, client, s, out1: 15m, out2: 0m).ConfigureAwait(true);
        await ExpectNumberAsync(app, s, c.ColumnDefId, 16m).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            Assert.False(
                await db.ApprovalStates.AnyAsync(a => a.DocumentId == s.Document.DocumentId && a.SheetDefId == c.SheetDefId).ConfigureAwait(true),
                "The refused submission left a state of the sheet");
        }

        (status, body) = await SubmitAsync(client, s, c.SheetDefId).ConfigureAwait(true);
        Assert.True(status == HttpStatusCode.NoContent, $"The second submission: {(int)status} {body}\n{app.ErrorsText}");
        await ExpectNumberAsync(app, s, c.ColumnDefId, 16m).ConfigureAwait(true);
    }

    /// <summary>What happens once, right before a pass asks for the lock of a sheet.</summary>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="sheetCopyId">Copy; <c>null</c> - the original.</param>
    internal sealed class SheetLockStep(int sheetDefId, long? sheetCopyId = null)
    {
        private Func<Task>? _before;
        private int _fired;

        public bool Fired => Volatile.Read(ref _fired) > 0;

        public void Arm(Func<Task> before) => _before = before;

        /// <param name="args">Arguments of the gate: document, sheet, month and, for a copy, its id.</param>
        public Func<Task>? Take(object?[]? args)
        {
            if (args is not [_, int id, _, var last, ..] || id != sheetDefId || (last as long?) != sheetCopyId || Interlocked.Exchange(ref _before, null) is not { } before)
            {
                return null;
            }

            Interlocked.Increment(ref _fired);
            return before;
        }
    }

    /// <summary>The real gate with the step.</summary>
#pragma warning disable CA1852 // DispatchProxy derives from it at run time.
    internal class StepAtSheetLock : DispatchProxy
#pragma warning restore CA1852
    {
        private SheetEditGate _inner = null!;
        private SheetLockStep _step = null!;

        public static void Register(IServiceCollection services, SheetLockStep step)
            => services.AddScoped(sp =>
            {
                var proxy = Create<ISheetEditGate, StepAtSheetLock>();
                var gate = (StepAtSheetLock)(object)proxy;
                gate._inner = ActivatorUtilities.CreateInstance<SheetEditGate>(sp);
                gate._step = step;
                return proxy;
            });

        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            return targetMethod.Name is nameof(ISheetEditGate.EnterEditAsync) or nameof(ISheetEditGate.EnterEditNoWaitAsync)
                       or nameof(ISheetEditGate.EnterCopyEditAsync) or nameof(ISheetEditGate.EnterCopyEditNoWaitAsync)
                   && _step.Take(args) is { } before
                ? AfterAsync(before, () => (Task<DocumentStatus>)Call(targetMethod, args)!)
                : Call(targetMethod, args);
        }

        private static async Task<DocumentStatus> AfterAsync(Func<Task> before, Func<Task<DocumentStatus>> enter)
        {
            await before().ConfigureAwait(false);
            return await enter().ConfigureAwait(false);
        }

        private object? Call(MethodInfo method, object?[]? args)
            => method.Invoke(_inner, BindingFlags.DoNotWrapExceptions, binder: null, args, culture: null);
    }
}
