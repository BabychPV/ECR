// tests/Ecr.Infrastructure.Tests/Persistence/ArchivedYearStates.cs
using Ecr.TestKit;
using Microsoft.Data.SqlClient;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// Every state in which a month of a document can lie between the live tables and the archive: the copy of a move that failed, the archive,
/// and each committed step of a return that was cut off.
/// </summary>
/// <remarks>
/// The move and the end of the return are the real procedures. The steps between are the statements of <c>arc.usp_ArchiveYear</c> and
/// <c>arc.usp_RestoreYear</c> for one document, in their order; each is committed by itself there.
/// </remarks>
internal sealed class ArchivedYearStates(string connectionString, TestDocument document)
{
    /// <summary>The month lies in the live tables only.</summary>
    public const string Live = "live";

    /// <summary>The month lies in the archive only.</summary>
    public const string Archived = "archived";

    private const int Seconds = 300;

    private int Period => document.PeriodKey.Value;

    /// <summary>Goes through all states, asks in each, and leaves the month live. The answers are in the order of the states.</summary>
    /// <param name="ask">The question; its text is the answer.</param>
    /// <param name="beforeReturn">What has to be put in order before the month can be given back.</param>
    public async Task<List<(string State, string Answer)>> AskInEachAsync(Func<Task<string>> ask, string beforeReturn = "")
    {
        var answers = new List<(string, string)>();
        async Task AskAsync(string state) => answers.Add((state, await ask()));

        await AskAsync(Live);
        try
        {
            await ExecuteAsync(CopyCells);
            await AskAsync("a move cut off after the cells");
            await ExecuteAsync(CopyRest);
            await AskAsync("the copy of a move that failed");
            await ExecuteAsync(ForgetUses);
            await AskAsync("an old copy, made before the use was entered");
        }
        finally
        {
            await ExecuteAsync(RemoveCopy);
        }

        await ExecuteAsync($"""
            UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01'
             WHERE Id IN (SELECT DISTINCT ProjectId FROM doc.Period WHERE PeriodKey = {Period});
            EXEC arc.usp_ArchiveYear @ProjectId = {document.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {Period}, @ToPeriodKey = {Period};
            """);
        try
        {
            await AskAsync(Archived);
            await ExecuteAsync(ReturnTables);
            await AskAsync("given back: tables");
            await ExecuteAsync(ReturnRows);
            await AskAsync("given back: tables, rows");
            await ExecuteAsync(Run("Running"));
            await AskAsync("given back: tables, rows; the return is running");
            await ExecuteAsync(Run("Failed"));
            await ExecuteAsync(beforeReturn + ReturnCells);
            await AskAsync("given back: tables, rows, cells");
            await ExecuteAsync(ReturnParts);
            await AskAsync("given back, the archive is not emptied");
        }
        finally
        {
            await ExecuteAsync(
                $"{beforeReturn} EXEC arc.usp_RestoreYear @ProjectId = {document.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {Period}, @ToPeriodKey = {Period};");
        }

        await AskAsync("given back");
        return answers;
    }

    private string Tables(string schema) => $"""
        {schema}.TableInstance AS i WHERE i.PeriodKey = {Period} AND i.DocumentId = {document.DocumentId}
        """;

    private string Rows(string schema) => $"""
        {schema}.TableRow AS r JOIN {schema}.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
         WHERE i.PeriodKey = {Period} AND i.DocumentId = {document.DocumentId}
        """;

    private string Cells(string schema) => $"{schema}.CellValue AS c JOIN {schema}.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId "
        + $"JOIN {schema}.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId "
        + $"WHERE i.PeriodKey = {Period} AND i.DocumentId = {document.DocumentId}";

    private string CopyCells => $"""
        INSERT INTO arc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString, ValueNumeric, ValueDate, ValueBool,
                                   ValueRegistryEntryId, ValueUnitId, IsCalculated, IsEmpty)
        SELECT c.PeriodKey, c.TableRowId, c.ColumnDefId, c.TableDefId, c.ValueString, c.ValueNumeric, c.ValueDate, c.ValueBool,
               c.ValueRegistryEntryId, c.ValueUnitId, c.IsCalculated, c.IsEmpty FROM {Cells("doc")};
        """;

    private string CopyRest => $"""
        INSERT INTO arc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
        SELECT r.PeriodKey, r.Id, r.TableInstanceId, r.RowKey, r.RowDefId, r.Ordinal, r.IsDeleted, r.IsOrphaned, r.ModifiedAt FROM {Rows("doc")};
        INSERT INTO arc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
        SELECT i.PeriodKey, i.Id, i.DocumentId, i.TableDefId, i.CreatedAt, i.ModifiedAt, i.SheetCopyId FROM {Tables("doc")};
        INSERT INTO arc.CellPermitPart (PeriodKey, Id, DocumentId, TableDefId, SheetCopyId, RowKey, ColumnDefId, PartNo, RegistryEntryId, DayFrom,
                                        DayTo, ValueNumeric, MethodologyId, OutputCode, SubstanceEntryId)
        SELECT PeriodKey, Id, DocumentId, TableDefId, SheetCopyId, RowKey, ColumnDefId, PartNo, RegistryEntryId, DayFrom, DayTo, ValueNumeric,
               MethodologyId, OutputCode, SubstanceEntryId
          FROM doc.CellPermitPart WHERE PeriodKey = {Period} AND DocumentId = {document.DocumentId};
        """;

    private string ForgetUses => $"""
        UPDATE c SET c.ValueRegistryEntryId = NULL, c.ValueUnitId = NULL FROM {Cells("arc")};
        DELETE arc.CellPermitPart WHERE PeriodKey = {Period} AND DocumentId = {document.DocumentId};
        """;

    /// <summary>By the rows of the live tables: a copy that was cut off has none of its own yet.</summary>
    private string RemoveCopy => $"""
        DELETE arc.CellValue WHERE PeriodKey = {Period} AND TableRowId IN (SELECT r.Id FROM {Rows("doc")});
        DELETE arc.TableRow WHERE PeriodKey = {Period} AND Id IN (SELECT r.Id FROM {Rows("doc")});
        DELETE arc.TableInstance WHERE PeriodKey = {Period} AND DocumentId = {document.DocumentId};
        DELETE arc.CellPermitPart WHERE PeriodKey = {Period} AND DocumentId = {document.DocumentId};
        """;

    private string ReturnTables => $"""
        INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
        SELECT i.PeriodKey, i.Id, i.DocumentId, i.TableDefId, i.CreatedAt, i.ModifiedAt, i.SheetCopyId FROM {Tables("arc")};
        """;

    private string ReturnRows => $"""
        INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
        SELECT r.PeriodKey, r.Id, r.TableInstanceId, r.RowKey, r.RowDefId, r.Ordinal, r.IsDeleted, r.IsOrphaned, r.ModifiedAt FROM {Rows("arc")};
        """;

    private string ReturnCells => $"""
        INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString, ValueNumeric, ValueDate, ValueBool,
                                   ValueRegistryEntryId, ValueUnitId, IsCalculated, IsEmpty)
        SELECT c.PeriodKey, c.TableRowId, c.ColumnDefId, c.TableDefId, c.ValueString, c.ValueNumeric, c.ValueDate, c.ValueBool,
               c.ValueRegistryEntryId, c.ValueUnitId, c.IsCalculated, c.IsEmpty FROM {Cells("arc")};
        """;

    private string ReturnParts => $"""
        INSERT INTO doc.CellPermitPart (PeriodKey, DocumentId, TableDefId, SheetCopyId, RowKey, ColumnDefId, PartNo, RegistryEntryId, DayFrom,
                                        DayTo, ValueNumeric, MethodologyId, OutputCode, SubstanceEntryId)
        SELECT PeriodKey, DocumentId, TableDefId, SheetCopyId, RowKey, ColumnDefId, PartNo, RegistryEntryId, DayFrom, DayTo, ValueNumeric,
               MethodologyId, OutputCode, SubstanceEntryId
          FROM arc.CellPermitPart WHERE PeriodKey = {Period} AND DocumentId = {document.DocumentId};
        """;

    /// <summary>The journal of a return: started, then marked as failed, so that nothing waits for it.</summary>
    private string Run(string status) => status == "Running"
        ? $"""
            INSERT INTO itg.ArchiveRun (ProjectId, Direction, FromPeriodKey, ToPeriodKey, StartedAt, Status)
            VALUES ({document.ProjectId}, N'FromArchive', {Period}, {Period}, SYSUTCDATETIME(), N'Running');
            """
        : $"""
            UPDATE itg.ArchiveRun SET Status = N'{status}', FinishedAt = SYSUTCDATETIME()
             WHERE ProjectId = {document.ProjectId} AND Status = N'Running';
            """;

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = Seconds;
        await command.ExecuteNonQueryAsync();
    }
}
