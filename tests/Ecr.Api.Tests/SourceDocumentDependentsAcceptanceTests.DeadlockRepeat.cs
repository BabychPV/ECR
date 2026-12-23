using System.Globalization;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>What a person and the numbers see when a write of cells loses a deadlock (error 1205).</summary>
public sealed partial class SourceDocumentDependentsAcceptanceTests
{
    /// <summary>
    /// A second connection forces a real deadlock and the application loses it once: in the person's edit, or in the write of the formula
    /// after it. The person gets 200, the whole transaction is repeated, so both numbers are the new ones and the journal has each change once.
    /// </summary>
    /// <remarks>
    /// The other connection first holds what the write asks for last, waits until the write stands behind it, and then asks for what the
    /// write holds already. Its priority is higher, so the victim is always the application; it changes nothing and rolls back.
    /// MUTATION: the transaction without the execution strategy (<c>UnitOfWork.ExecuteInTransactionAsync</c>) - red.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "fx-first-calculation-deadlock-with-edit")]
    public async Task A_write_that_loses_a_deadlock_is_repeated_as_a_whole(bool inTheFormula)
    {
        var s = await ArrangeAsync(consumerInput: true).ConfigureAwait(true);
        var (rowKey, inputCode) = await InputCellAsync(s).ConfigureAwait(true);
        var inputId = s.Consumer.ColumnDefIds[1];
        int formulaId;
        await using (var db = s.Builder.CreateContext())
        {
            formulaId = await db.ColumnDefs.AsNoTracking()
                .Where(c => c.TableDefId == s.Consumer.TableDefId && c.Code == OwnFormulaColumn)
                .Select(c => c.Id).SingleAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);

        // Both cells exist, nothing is being calculated.
        await EnterAsync(app, client, s, rowKey, inputCode, 3).ConfigureAwait(true);
        await ExpectOwnFormulaAsync(app, s, 6m).ConfigureAwait(true);

        var row = s.Consumer.RowIds[0].ToString(CultureInfo.InvariantCulture);
        var instance = $"UPDATE doc.TableInstance SET ModifiedAt = ModifiedAt WHERE PeriodKey = {PeriodKeyValue} AND Id = {s.Consumer.TableInstanceId}";
        var tableRow = $"UPDATE doc.TableRow SET ModifiedAt = ModifiedAt WHERE PeriodKey = {PeriodKeyValue} AND Id = {row}";
        string Cell(int column)
            => $"UPDATE doc.CellValue SET IsEmpty = IsEmpty WHERE PeriodKey = {PeriodKeyValue} AND TableRowId = {row} AND ColumnDefId = {column}";
        var (first, second) = inTheFormula ? (instance, Cell(formulaId)) : (Cell(inputId), tableRow);

        await using var other = new SqlConnection(sql.ConnectionString);
        await other.OpenAsync().ConfigureAwait(true);
        var journal = await NumberAsync(other, "SELECT ISNULL(MAX(Id), 0) FROM aud.CellChange").ConfigureAwait(true);
        using var watch = new SqlDeadlockWatch("MERGE doc.CellValue");

        await ExecuteAsync(other, "SET DEADLOCK_PRIORITY HIGH; BEGIN TRANSACTION; " + first).ConfigureAwait(true);
        var edit = EnterAsync(app, client, s, rowKey, inputCode, 7);
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(12); // the write itself waits 15 s for a lock
        while (await NumberAsync(other, "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @@SPID").ConfigureAwait(true) == 0)
        {
            Assert.True(DateTime.UtcNow < until, $"No write came to wait.\n{app.ErrorsText}");
            await Task.Delay(50).ConfigureAwait(true);
        }

        await ExecuteAsync(other, second).ConfigureAwait(true);
        await ExecuteAsync(other, "ROLLBACK").ConfigureAwait(true);

        await edit.ConfigureAwait(true); // 200, or the assertion inside fails
        await ExpectOwnFormulaAsync(app, s, 14m).ConfigureAwait(true);

        var victim = Assert.Single(watch.Victims);
        Assert.Contains(inTheFormula ? "UPDATE doc.TableInstance" : "MERGE doc.CellValue", victim, StringComparison.Ordinal);

        await using (var db = s.Builder.CreateContext())
        {
            var entered = await db.CellValues.AsNoTracking()
                .Where(c => c.PeriodKeyValue == PeriodKeyValue && c.TableRowId == s.Consumer.RowIds[0] && c.ColumnDefId == inputId)
                .Select(c => c.ValueNumeric).SingleAsync().ConfigureAwait(true);
            Assert.Equal(7m, entered);
        }

        foreach (var column in new[] { inputId, formulaId })
        {
            Assert.Equal(1, await NumberAsync(
                    other,
                    $"SELECT COUNT(*) FROM aud.CellChange WHERE Id > {journal} AND PeriodKey = {PeriodKeyValue} AND TableRowId = {row} AND ColumnDefId = {column}")
                .ConfigureAwait(true));
        }
    }

    private static async Task ExecuteAsync(SqlConnection connection, string text)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private static async Task<long> NumberAsync(SqlConnection connection, string text)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        return Convert.ToInt64(await command.ExecuteScalarAsync().ConfigureAwait(false), CultureInfo.InvariantCulture);
    }
}
