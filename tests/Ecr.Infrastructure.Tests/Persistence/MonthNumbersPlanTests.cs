// tests/Ecr.Infrastructure.Tests/Persistence/MonthNumbersPlanTests.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The statements that a calculation writes its journals with have hints, and with a hint the server may find no plan at all (error 8622): then every
/// calculation of the document fails. Each form they are asked in is planned here, on the real tables.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage6)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "calculation-open-at-the-approval")]
public sealed class MonthNumbersPlanTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 3, 2, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>The changed numbers of a month are written down.</summary>
    /// <param name="periodKey">Month.</param>
    /// <param name="olderRun">The month has a run already.</param>
    /// <param name="conditions">Columns in the condition of the binding; -1 - a column that does not exist.</param>
    [Theory]
    [InlineData(202602, false, 0)]
    [InlineData(202602, false, 1)]
    [InlineData(202602, true, 0)]
    [InlineData(202602, true, 1)]
    [InlineData(202602, true, 2)]
    [InlineData(202602, true, -1)]
    [InlineData(202302, false, 0)]
    [InlineData(202302, true, 1)]
    public async Task The_changed_numbers_of_a_month_are_written_in_every_form(int periodKey, bool olderRun, int conditions)
    {
        var doc = await ArrangeAsync(periodKey);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        if (olderRun)
        {
            await RunAsync(db, doc, current: true);
        }

        var run = await RunAsync(db, doc, current: false);
        var match = JsonSerializer.Serialize(
            conditions < 0
                ? new Dictionary<string, string> { ["0"] = "x" }
                : doc.ColumnDefIds.Take(conditions).ToDictionary(c => c.ToString(CultureInfo.InvariantCulture), _ => "x"));
        await using var transaction = await db.Database.BeginTransactionAsync();
        await MonthNumbers.WriteAsync(
            db, Now, doc.DocumentId, doc.TemplateVersionId, periodKey, run, userId: null,
            [new MonthNumbers.ResultColumn(doc.TableDefId, doc.ColumnDefIds[^1], 1, "Q", Condition: match)], [], CancellationToken.None);
        await transaction.CommitAsync();

        // No result in either run, so nothing has changed.
        Assert.Equal(
            0,
            await db.Database
                .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM aud.StructureChange WHERE Operation = {MonthNumbers.Operation} AND TemplateVersionId = {doc.TemplateVersionId}")
                .SingleAsync());
    }

    /// <summary>A calculated value goes into the journal of cells, in a transaction and without one, with an approval and without.</summary>
    /// <param name="approved">A sheet of the document is approved.</param>
    /// <param name="inTransaction">The writer has a transaction.</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_calculated_value_is_journaled_right_after_the_last_approval(bool approved, bool inTransaction)
    {
        var doc = await ArrangeAsync(202602, approved);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await using var transaction = inTransaction ? await db.Database.BeginTransactionAsync() : null;
        await new AuditWriter(db).WriteCellChangesAsync(
            [
                new CellChangeRecord(
                    Now.AddDays(-1), new CellAddress(doc.PeriodKey, doc.RowIds[0], doc.ColumnDefIds[0]), doc.DocumentId, "r", "1", "2", ChangedByUserId: 0,
                    CellChangeOrigins.Recalculation, IsLateEdit: false, CorrelationId: null),
            ],
            CancellationToken.None);
        if (transaction is not null)
        {
            await transaction.CommitAsync();
        }

        var after = await db.Database
            .SqlQuery<int>($"SELECT DATEDIFF(MILLISECOND, {Now}, MAX(ChangedAt)) AS Value FROM aud.CellChange WHERE DocumentId = {doc.DocumentId}")
            .SingleAsync();
        Assert.Equal(approved ? 1 : -86_400_000, after);
    }

    private async Task<TestDocument> ArrangeAsync(int periodKey, bool approved = true)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey, columnCount: 3, rowCount: 1);
        if (approved)
        {
            await using var db = builder.CreateContext();
            var state = new ApprovalState(doc.DocumentId, doc.SheetDefId, periodKey);
            state.Submit(userId: 1, Now.AddHours(-1));
            state.Approve(userId: 1, Now);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
        }

        return doc;
    }

    private static async Task<long> RunAsync(EcrDbContext db, TestDocument doc, bool current)
    {
        var run = new CalculationRun(doc.ProjectId, doc.PeriodKey.Value, triggeredByUserId: null, Now, doc.DocumentId);
        run.Complete("Succeeded", Now.AddSeconds(1), profileJson: null, errorMessage: null);
        if (current)
        {
            run.MakeCurrent();
        }

        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        return run.Id;
    }
}
