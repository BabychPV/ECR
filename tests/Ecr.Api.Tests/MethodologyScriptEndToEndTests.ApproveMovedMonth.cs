using System.Net;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>H06, the other order: a change of what the sheet was calculated with is written first, and the approval comes after it.</summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    /// <summary>
    /// The approval has looked at the month and waits for the sheet, which a change of the registry holds until its commit. The number in the
    /// sheet is one of the old entry by then: the approval is refused, nobody approves a number without being told that it is old.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H06")]
    public async Task An_approval_that_waited_for_a_change_of_the_registry_is_refused()
    {
        var s = await ArrangeAsync(209911, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        var code = "AMM_" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = s.Builder.CreateContext();
        var registry = new RegistryDef(EcrCode.Create(code), Name("factors"), isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync().ConfigureAwait(true);
        var field = new RegistryFieldDef(registry.Id, EcrCode.Create("FACTOR"), Name("factor"), CellDataType.Decimal, 1);
        var entry = new RegistryEntry(registry.Id, EcrCode.Create("C1"), Name("c1"), 1, DateTime.UtcNow);
        db.AddRange(field, entry, new DocumentSheet(s.Document.DocumentId, s.Document.SheetDefId));
        await db.SaveChangesAsync().ConfigureAwait(true);
        var value = new RegistryValue(entry.Id, field.Id);
        value.Set(CellDataType.Decimal, 2m, null);
        db.RegistryValues.Add(value);
        await db.SaveChangesAsync().ConfigureAwait(true);

        using var app = AppWithoutAutomaticRecalculation();
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var m = await CreateScriptVersionAsync(u.Author, "R").ConfigureAwait(true);
        await SaveTextAsync(
            u.Author, m,
            $"rows from {s.TableCode};\nvar factor = REGFIELD(REGFIND(\"{code}\", \"C1\"), \"FACTOR\");\noutput OUT_A : t = row.{s.ValueColumn} * factor;")
            .ConfigureAwait(true);
        await AddGoldenAsync(u.Author, m, s, rowIndex: 0, value: 10m, extra: [], expected: """{"OUT_A":20}""").ConfigureAwait(true);
        await PublishAsync(u.Publisher, m).ConfigureAwait(true);
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);

        using var approver = await SignInAsync(app, ["Document.View"], s, GrantLevel.Approve).ConfigureAwait(true);
        var submitted = await WorkflowAsync(
            approver, s, "submit", new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, acknowledgeWarnings = true }).ConfigureAwait(true);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, submitted.Body);

        await using var changing = s.Builder.CreateContext();
        await using var transaction = await changing.Database.BeginTransactionAsync().ConfigureAwait(true);
        await new SheetEditGate(changing)
            .EnterEditAsync(s.Document.DocumentId, s.Document.SheetDefId, new PeriodKey(s.PeriodKey), CancellationToken.None).ConfigureAwait(true);
        await changing.RegistryValues.Where(v => v.RegistryEntryId == entry.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(v => v.ValueNumeric, (decimal?)3m)).ConfigureAwait(true);
        var now = DateTime.UtcNow;
        await changing.RegistryDefs.Where(d => d.Id == registry.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.DataRevision, d => d.DataRevision + 1).SetProperty(d => d.DataChangedAt, now))
            .ConfigureAwait(true);

        var approval = ApproveAsync(approver, s, null);
        var waited = await ApprovalWaitsAsync(approval).ConfigureAwait(true);
        await transaction.CommitAsync().ConfigureAwait(true);
        var refused = await approval.ConfigureAwait(true);

        Assert.True(waited, $"The approval did not wait for the sheet: {(int)refused.Status} {refused.Body}");
        Assert.True(refused.Status == HttpStatusCode.Conflict, $"{(int)refused.Status} {refused.Body}");
        Assert.Contains(OutOfDateApproval.MovedMessageKey + "\"", refused.Body, StringComparison.Ordinal);
        var state = await db.ApprovalStates.AsNoTracking().SingleAsync(a => a.DocumentId == s.Document.DocumentId).ConfigureAwait(true);
        Assert.Equal(DocumentStatus.Submitted, state.Status);
    }

    /// <summary><c>true</c> - somebody waits for the lock of a sheet; <c>false</c> - the approval ended without that.</summary>
    private async Task<bool> ApprovalWaitsAsync(Task approval)
    {
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        for (var attempt = 0; attempt < 200 && !approval.IsCompleted; attempt++)
        {
            var waiting = await db.Database.SqlQueryRaw<int>(
                """
                SELECT COUNT(*) AS Value FROM sys.dm_tran_locks
                 WHERE resource_type = 'APPLICATION' AND request_status = 'WAIT' AND resource_database_id = DB_ID()
                   AND resource_description LIKE '%sheet-edit%'
                """).SingleAsync().ConfigureAwait(false);
            if (waiting > 0)
            {
                return true;
            }

            await Task.Delay(50).ConfigureAwait(false);
        }

        return false;
    }
}
