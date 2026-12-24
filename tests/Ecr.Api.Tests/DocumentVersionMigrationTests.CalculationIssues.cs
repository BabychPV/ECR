// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.CalculationIssues.cs
using System.Net;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ R3 row-active-condition F2 AC-16 (rehearsal AC-7 on EcrLandB24Row, Issues 353→352): a version migration moves the
/// table instances to the target <c>TableDef</c>, but the current calculation issues (<c>calc.CalculationIssue</c>, keyed by
/// <c>TableDefId</c>) stayed on the source one. The next run of that period does not recalculate an approved sheet (B79), and
/// its issue carry-over (<c>CalculationIssueStore.CarryOverAsync</c>) matches the instance by <c>TableDefId</c> — the issue was
/// not carried and disappeared with the superseded run (doc 100, 202611, T3_00 NoMatchingRule).
/// </summary>
/// <remarks>
/// Mutation proof: drop the <c>calc.CalculationIssue</c> UPDATE from <c>DocumentVersionMigrationStore.InstancesSql</c> — the
/// test turns red (the issue keeps the source <c>TableDefId</c>).
/// </remarks>
public sealed partial class DocumentVersionMigrationTests
{
    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    [Trait("Task", "R3-F2-AC16")]
    public async Task Проблеми_розрахунку_затвердженого_аркуша_переїжджають_на_таблицю_нової_версії()
    {
        var s = await ArrangeAsync(Target.AddsC4Only, submitted: true, approved: true).ConfigureAwait(true);
        var period = s.Doc.PeriodKey.Value;
        long issueId;
        await using (var arrange = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var projectId = s.Doc.ProjectId;
            var documentId = s.Doc.DocumentId;
            var tableDefId = s.Doc.TableDefId;
            var runId = await arrange.Database
                .SqlQuery<long>($"""
                    INSERT calc.CalculationRun (ProjectId, PeriodKey, Status, StartedAt, FinishedAt, DocumentId)
                    OUTPUT INSERTED.Id AS Value
                    VALUES ({projectId}, {period}, N'Current', SYSUTCDATETIME(), SYSUTCDATETIME(), {documentId});
                    """)
                .ToListAsync().ConfigureAwait(true);
            issueId = (await arrange.Database
                .SqlQuery<long>($"""
                    INSERT calc.CalculationIssue (DocumentId, PeriodKey, TableDefId, SheetCopyId, RowKey, RowNumber, Kind,
                                                  MethodologyId, CalculationRunId, DetectedAt)
                    OUTPUT INSERTED.Id AS Value
                    VALUES ({documentId}, {period}, {tableDefId}, NULL, N'b02ed', 2, N'NoMatchingRule', NULL, {runId[0]},
                            SYSUTCDATETIME());
                    """)
                .ToListAsync().ConfigureAwait(true))[0];
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        var response = await PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body} {app.ErrorsText}");

        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var issue = await db.CalculationIssues.AsNoTracking().SingleAsync(i => i.Id == issueId).ConfigureAwait(true);

        // ⛔ The subject: the issue follows its table instance to the target version (same key, same row, same run).
        Assert.Equal(s.TargetTableDefId, issue.TableDefId);
        var instanceTable = await db.TableInstances.AsNoTracking()
            .Where(t => t.PeriodKeyValue == period && t.Id == s.Doc.TableInstanceId)
            .Select(t => t.TableDefId).SingleAsync().ConfigureAwait(true);
        Assert.Equal(instanceTable, issue.TableDefId);
        Assert.Equal("b02ed", issue.RowKey);

        // ⛔ Review LOW-e: what AC-16 is about — the NEXT run does not recalculate the approved sheet (no evaluated tables); its
        // switch carries the issue over, and the old run is purged. The issue must still be there, on the new run.
        var old = issue.CalculationRunId;
        db.Methodologies.Add(new Ecr.Domain.Entities.Calculations.Methodology(
            Ecr.Domain.ValueObjects.EcrCode.Create($"AC16_{s.Tag}"), Name("AC-16")));
        await db.SaveChangesAsync().ConfigureAwait(true);
        var methodologyCode = $"AC16_{s.Tag}";
        var methodologyId = await db.Methodologies.Where(m => m.Code == methodologyCode).Select(m => m.Id).SingleAsync().ConfigureAwait(true);

        // The target table is bound (as the clone of a real version is): issues of an unbound table are removed by AN-160.
        db.CalculationBindings.Add(new Ecr.Domain.Entities.Configuration.CalculationBinding(
            s.TargetTableDefId, s.TargetColumns["C2"], methodologyId, "OUT1", "{}"));
        await db.SaveChangesAsync().ConfigureAwait(true);
        var next = (await db.Database
            .SqlQuery<long>($"""
                INSERT calc.CalculationRun (ProjectId, PeriodKey, Status, StartedAt, DocumentId)
                OUTPUT INSERTED.Id AS Value
                VALUES ({s.Doc.ProjectId}, {period}, N'Running', SYSUTCDATETIME(), {s.Doc.DocumentId});
                """)
            .ToListAsync().ConfigureAwait(true))[0];
        await using (var scope = app.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<Ecr.Application.Calculations.RunCalculationHandler>()
                .CompleteAsync(next, new Ecr.Application.Calculations.ModuleProfile(), CancellationToken.None).ConfigureAwait(true);
        }

        Assert.False(await db.CalculationRuns.AsNoTracking().AnyAsync(r => r.Id == old).ConfigureAwait(true), "old run must be purged");
        var survived = await db.CalculationIssues.AsNoTracking().SingleAsync(i => i.Id == issueId).ConfigureAwait(true);
        Assert.Equal((next, s.TargetTableDefId), (survived.CalculationRunId, survived.TableDefId));
    }
}
