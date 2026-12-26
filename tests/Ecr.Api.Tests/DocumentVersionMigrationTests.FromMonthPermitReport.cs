using System.Globalization;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F222: a move of the template from a month on takes the permit changes of the document to the new version for all months, and the months before it
/// stay on the old one. A report by permit still has to find the changes of such a month, or its numbers go to a permit that was over.
/// </summary>
public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>
    /// February of row 1 lies before the move; its permit changes on the 15th. The typed number, the formula number and the result of a methodology
    /// belong to the permit of the last day; February divided by hand gives a line for each part.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F222")]
    public async Task A_report_of_a_month_before_the_move_finds_the_permit_of_its_last_day()
    {
        var (w, _) = await L5ArrangePermitWorldAsync().ConfigureAwait(true);
        using (w)
        {
            var february = w.Instances[209902];
            var numbers = $"SELECT CONCAT(PermitEntryCode, N'|', PartNo, N'|', FORMAT(ValueNumeric, N'0.##', N'en-US')) FROM rpt.v_DocumentNumbersByPermit "
                          + $"WHERE DocumentId = {w.DocumentId} AND PeriodKey = 209902 AND RowKey = N'{february.RowKeys[0]}' AND ColumnCode = N'{SharedColumn(w)}' ORDER BY PartNo";
            var rest = "L5REST" + w.S.Tag;

            Assert.Equal([$"{rest}||902"], await TextsAsync(numbers).ConfigureAwait(true));

            await TextsAsync($"""
                DECLARE @run bigint, @version int;
                INSERT INTO calc.Methodology (Code, NameL10n) VALUES (N'F222{w.S.Tag}', N'{"{}"}');
                INSERT INTO calc.MethodologyVersion (MethodologyId, Version, Level, Status, CreatedAt, CreatedByUserId) VALUES (SCOPE_IDENTITY(), N'1', 0, 0, '2099-02-10', {w.S.UserId});
                SET @version = SCOPE_IDENTITY();
                INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
                VALUES ({w.ProjectId}, 209902, {w.DocumentId}, N'Current', '2099-02-10', '2099-02-10');
                SET @run = SCOPE_IDENTITY();
                INSERT INTO calc.CalculationResult (Id, PeriodKey, CalculationRunId, MethodologyVersionId, DocumentId, TableInstanceId, SourceRowKey, OutputCode, Value, UnitId)
                VALUES (NEXT VALUE FOR calc.CalculationResultSeq, 209902, @run, @version, {w.DocumentId}, {february.TableInstanceId}, N'{february.RowKeys[0]}', N'OUT', 7,
                        (SELECT MIN(Id) FROM uom.Unit));
                """).ConfigureAwait(true);
            Assert.Equal(
                [$"{rest}|row"],
                await TextsAsync($"SELECT CONCAT(PermitEntryCode, N'|', PermitSource) FROM rpt.v_CalculationResult WHERE DocumentId = {w.DocumentId} AND MethodologyCode = N'F222{w.S.Tag}'")
                    .ConfigureAwait(true));

            await DivideFebruaryAsync(w).ConfigureAwait(true);
            Assert.Equal([$"{rest}|1|500", $"{rest}|2|402"], await TextsAsync(numbers).ConfigureAwait(true));
        }
    }

    private async Task<List<string>> TextsAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // ids, tags and row keys of the test itself
        command.CommandText = query;
#pragma warning restore CA2100
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        var texts = new List<string>();
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            texts.Add(Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? string.Empty);
        }

        return texts;
    }
}
