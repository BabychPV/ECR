using System.Data;
using System.Text.Json;
using Ecr.Application.Permits;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// F354: the same question for everybody at once, with the batch of the reader's own question: other projects, another answer. To read the cells of all permits
/// together costs fewer pages, but more time where it counts: 109 s of processor time instead of 47 s for a million cells. The checks of all rows together
/// took four times as long as those of one row at a time.
/// </summary>
public sealed partial class PermitTaskStore
{
    /// <summary>All projects that are still worked on.</summary>
    private const string AllProjects = "FROM (SELECT p.Id, p.PeriodKind FROM doc.Project AS p WHERE p.Status <> @archived) AS pr";

    /// <summary>
    /// The permits, then for each of them only what the rights are decided by. The document that stands for the others is the same for all permits, so the
    /// limits of a reader are asked for few documents. A document with an assignment stands for itself alone: who takes part in it has limits of their own.
    /// </summary>
    private const string PermitsAndPlaces = """
        SELECT CAST(u.Id AS bigint), u.RegistryDefId, u.Number, u.EndsOn
          FROM @due AS u
         WHERE EXISTS (SELECT 1 FROM @place AS pl WHERE pl.PermitId = u.Id)
         ORDER BY u.EndsOn, u.Number, u.Id;
        SELECT CAST(g.PermitId AS bigint), g.ProjectId, g.PeriodKey, g.ColumnDefId,
               MIN(MIN(g.DocumentId)) OVER (PARTITION BY g.ProjectId, g.TemplateId, g.CreatedByUserId, g.Own),
               CASE WHEN g.Own IS NULL THEN g.CreatedByUserId END
          FROM (SELECT pl.PermitId, pl.PeriodKey, pl.ColumnDefId, d.Id AS DocumentId, d.ProjectId, d.TemplateId, d.CreatedByUserId,
                       CASE WHEN EXISTS (SELECT 1 FROM doc.EditAssignment AS a WHERE a.DocumentId = d.Id) THEN d.Id END AS Own
                  FROM @place AS pl
                  JOIN doc.Document AS d ON d.Id = pl.DocumentId) AS g
         GROUP BY g.PermitId, g.ProjectId, g.TemplateId, g.CreatedByUserId, g.Own, g.PeriodKey, g.ColumnDefId
        OPTION (RECOMPILE);
        """;

    private static readonly string BatchOfAll = Compose(AllProjects, PermitsAndPlaces);

    /// <inheritdoc />
    public Task<PermitTaskIndex> SearchAllAsync(IReadOnlyCollection<int> registryDefIds, DateOnly today, DateOnly lastEnd, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registryDefIds);
        return db.Database.CreateExecutionStrategy().ExecuteAsync(token => ReadAllAsync(registryDefIds, today, lastEnd, token), ct);
    }

    private async Task<PermitTaskIndex> ReadAllAsync(IReadOnlyCollection<int> registryDefIds, DateOnly today, DateOnly lastEnd, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = CommandOfAll(registryDefIds, today, lastEnd);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var index = new PermitTaskIndex.Builder();
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                index.AddPermit(reader.GetInt64(0), reader.GetInt32(1), reader.GetString(2), reader.GetFieldValue<DateOnly>(3));
            }

            await reader.NextResultAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                index.AddPlace(
                    reader.GetInt64(0),
                    new PermitTaskPlaceKind(reader.GetInt32(1), reader.GetInt64(4), Number(reader, 2), Number(reader, 3), Number(reader, 5)));
            }

            return index.Build();

            static int? Number(SqlDataReader row, int column) => row.IsDBNull(column) ? null : row.GetInt32(column);
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The command of <see cref="SearchAllAsync"/> on the connection of the context.</summary>
    internal SqlCommand CommandOfAll(IReadOnlyCollection<int> registryDefIds, DateOnly today, DateOnly lastEnd)
    {
        var command = ((SqlConnection)db.Database.GetDbConnection()).CreateCommand();
        command.CommandText = BatchOfAll;
        command.CommandTimeout = db.Database.GetCommandTimeout() ?? command.CommandTimeout;
        command.Parameters.Add("@registries", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(registryDefIds);
        command.Parameters.Add("@only", SqlDbType.NVarChar, -1).Value = DBNull.Value;
        command.Parameters.Add("@most", SqlDbType.Int).Value = int.MaxValue;
        command.Parameters.Add("@today", SqlDbType.Date).Value = today;
        command.Parameters.Add("@lastEnd", SqlDbType.Date).Value = lastEnd;
        command.Parameters.AddRange(Constants());
        return command;
    }

    /// <summary>The values of the program that both batches name.</summary>
    private static SqlParameter[] Constants() =>
    [
        new("@numberRole", PermitFieldRoles.Number),
        new("@endRole", PermitFieldRoles.ActualEnd),
        new("@closed", (byte)PeriodState.Closed),
        new("@archived", (byte)ProjectStatus.Archived),
        new("@yearLayout", (byte)TemplateLayout.YearWithMonthColumns),
        new("@monthsInRows", (byte)TableLayoutKind.MonthsInRows),

        // Named: a constant zero without the name is taken for the type of the parameter, not for its value.
        new("@monthsInColumns", value: (byte)TableLayoutKind.MonthsInColumns),
        new("@perPeriod", (byte)TableLayoutKind.PerPeriodInstance),
        new("@monthly", value: (byte)PeriodKind.Monthly),
    ];
}
