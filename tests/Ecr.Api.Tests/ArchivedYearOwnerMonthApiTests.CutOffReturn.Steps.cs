// tests/Ecr.Api.Tests/ArchivedYearOwnerMonthApiTests.CutOffReturn.Steps.cs
using Ecr.TestKit;

namespace Ecr.Api.Tests;

public sealed partial class ArchivedYearOwnerMonthApiTests
{
    private const string Tables = "tables";
    private const string Rows = "tables and rows";
    private const string Running = "tables and rows, the return is running";
    private const string Again = "tables and rows, archived for the second time";

    /// <summary>A year that was archived and given back once before.</summary>
    private async Task ArchivedBeforeAsync(ApprovedJanuary january, string returned)
    {
        if (returned == Again)
        {
            await january.ArchiveAsync().ConfigureAwait(true);
            await RestoreAsync(january.Doc).ConfigureAwait(true);
        }
    }

    /// <summary>The first steps of <c>arc.usp_RestoreYear</c>, each committed by itself there: what is left when it stops after them.</summary>
    private Task GiveBackPartlyAsync(TestDocument doc, string returned)
        => ExecuteAsync($"""
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
            SELECT PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId
              FROM arc.TableInstance WHERE PeriodKey BETWEEN {January} AND {Last} AND DocumentId = {doc.DocumentId};
            IF {(returned == Tables ? 0 : 1)} = 1
            INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, ModifiedAt)
            SELECT r.PeriodKey, r.Id, r.TableInstanceId, r.RowKey, r.RowDefId, r.Ordinal, r.IsDeleted, r.ModifiedAt
              FROM arc.TableRow AS r
              JOIN arc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE i.PeriodKey BETWEEN {January} AND {Last} AND i.DocumentId = {doc.DocumentId};
            IF {(returned == Running ? 1 : 0)} = 1
            INSERT INTO itg.ArchiveRun (ProjectId, Direction, FromPeriodKey, ToPeriodKey, StartedAt, Status)
            VALUES ({doc.ProjectId}, N'FromArchive', {January}, {Last}, SYSUTCDATETIME(), N'Running');
            """);
}
