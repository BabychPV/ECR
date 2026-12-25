using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

public sealed partial class SourceDocumentSecondTemplateTests
{
    /// <summary>
    /// A script that reads another document gets the number of the approved month of that document, also after its binding is switched off,
    /// and the same one while the month is open and not recalculated: this reader takes the current results, not the bindings.
    /// </summary>
    /// <remarks>Red if the reader left out results without a present binding.</remarks>
    [Fact]
    [Trait("Requirement", "integ-approved-bindings-copy")]
    [Trait("AC", "AC-U")]
    public async Task Another_document_reads_the_approved_number_after_the_binding_is_switched_off()
    {
        var s = await ArrangeAsync("Calc.Total", zeroMonthRule: false);
        var now = DateTime.UtcNow;
        int sheet;
        await using (var db = sql.CreateContext())
        {
            sheet = await db.TableDefs.Where(t => t.Id == s.TableDefId).Select(t => t.SheetDefId).SingleAsync();
            var january = await db.ColumnDefs.Where(c => c.TableDefId == s.TableDefId && c.Code == s.MonthCodes[0]).Select(c => c.Id).SingleAsync();
            var methodology = await ApprovedMonths.MethodologyIdAsync(db);
            var version = new MethodologyVersion(methodology, "1.0", CalculationLevel.Configuration, 1, now);
            db.MethodologyVersions.Add(version);
            db.CalculationBindings.Add(new CalculationBinding(s.TableDefId, january, methodology, s.MonthCodes[0], "{}"));
            var run = new CalculationRun(s.ProjectId, Period, null, now, s.DocumentId);
            run.Complete("Succeeded", now.AddSeconds(1), null, null);
            run.MakeCurrent();
            db.CalculationRuns.Add(run);
            await db.SaveChangesAsync();

            var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
            await new CalculationResultStore(db, new TestClock(now)).WriteResultsAsync(
                run.Id,
                [
                    new CalculationOutput(
                        s.DocumentId, s.CalculatedKey, [new CalculationOutputValue(version.Id, null, s.MonthCodes[0], Result, unit)], [],
                        TableInstanceId: s.InstanceId),
                ],
                CancellationToken.None);
            await db.SaveChangesAsync();
        }

        await ApprovedMonths.ApproveAsync(sql, s.DocumentId, sheet, new PeriodKey(Period));
        Assert.Equal((1, Result), await TotalAsync());

        await ApprovedMonths.SwitchOffBindingsAsync(sql, s.TableDefId);
        Assert.Equal((1, Result), await TotalAsync());

        await using (var db = sql.CreateContext())
        {
            (await db.ApprovalStates.SingleAsync(a => a.DocumentId == s.DocumentId)).Reopen(1, "correction", now);
            await db.SaveChangesAsync();
        }

        Assert.Equal((1, Result), await TotalAsync());

        async Task<(int Month, decimal Value)> TotalAsync()
        {
            await using var db = sql.CreateContext();
            var data = await new SourceDocumentReader(db, new CalculationResultStore(db, new TestClock(now)))
                .GetAsync(s.ProjectId, s.TemplateCode, Year, CancellationToken.None);
            var total = Assert.Single(data!.Values, v => v.Row == "Total");
            return (total.Month, total.Value);
        }
    }
}
