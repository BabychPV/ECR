// tests/Ecr.Infrastructure.Tests/Persistence/ApprovedMonthKeepsStatusesTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// R4: switching a binding off removes the row statuses and the issues of its methodology at once - but not in a month that was
/// approved with it: its results stay, so what explains them stays too.
/// </summary>
/// <remarks>Mutations: drop the look at the approvals from one of the three statements - red.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class ApprovedMonthKeepsStatusesTests(SqlServerFixture sql)
{
    private static readonly DateTime T0 = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_binding_switched_off_leaves_an_approved_month_alone(bool approved)
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202806);
        await using var db = f.Builder.CreateContext();
        var (doc, table) = (f.Document.DocumentId, f.Document.TableInstanceId);
        db.CalculationBindings.Add(new CalculationBinding(f.Document.TableDefId, f.Document.ColumnDefIds[0], f.MethodologyId, "OUT1", "{}"));
        await db.SaveChangesAsync();

        var first = await PurgeKit.AddRunAsync(db, f, "Current", T0);
        db.CalculationIssues.Add(new CalculationIssue(doc, f.Period, f.Document.TableDefId, sheetCopyId: null, "R1", 1, null, first, T0));
        await db.SaveChangesAsync();
        var statuses = new CalculationRowStatusStore(db);
        await InTransactionAsync(db, () => statuses.WriteAsync(
            first, [new RowStatusInput(doc, table, "R1", f.MethodologyId, RowCalculationReason.Counted)], [table], [], CancellationToken.None));

        if (approved)
        {
            await InTransactionAsync(db, async () =>
            {
                var content = await new ApprovedContentStore(db).CaptureAsync(f.Document.SheetDefId, CancellationToken.None);
                var state = new ApprovalState(doc, f.Document.SheetDefId, f.Period);
                state.Submit(1, T0);
                state.Approve(1, T0);
                state.HoldApprovedContent(content.BindingSetId, content.RowMark);
                db.ApprovalStates.Add(state);
                await db.SaveChangesAsync();
            });
        }

        await db.Database.ExecuteSqlAsync($"UPDATE cfg.CalculationBinding SET IsActive = 0 WHERE TableDefId = {f.Document.TableDefId}");

        var left = approved ? 1 : 0;
        Assert.Equal(1 - left, await statuses.DeleteUnboundAsync(f.Document.TableDefId, f.MethodologyId, CancellationToken.None));
        Assert.Equal(1 - left, await new CalculationIssueStore(db, new TestClock(T0))
            .DeleteForUnboundTablesAsync(null, null, [f.Document.TableDefId], CancellationToken.None));
        Assert.Equal(left, (await statuses.ReadCurrentAsync(doc, f.Period, table, "R1", CancellationToken.None)).Count);

        // The next run does not calculate the approved sheet; its statuses move to the new run with its results.
        var second = await PurgeKit.AddRunAsync(db, f, "Running", T0.AddMinutes(5));
        await db.Database.ExecuteSqlAsync($"UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE Id = {first}");
        await db.Database.ExecuteSqlAsync($"UPDATE calc.CalculationRun SET Status = N'Current' WHERE Id = {second}");
        await InTransactionAsync(db, () => statuses.WriteAsync(second, [], [], [first], CancellationToken.None));
        Assert.Equal(left, (await statuses.ReadCurrentAsync(doc, f.Period, table, "R1", CancellationToken.None)).Count);
    }

    private static async Task InTransactionAsync(EcrDbContext db, Func<Task> action)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await action();
        await tx.CommitAsync();
    }
}
