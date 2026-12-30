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
/// <remarks>
/// A million cells are 47 seconds, near the limit of a command. So the permits are searched for in parts of <see cref="CellsOfPart"/> cells: more cells are more
/// parts, not longer ones.
/// ⚠ The smallest part is one permit: one with more than about 600,000 cells in open months does not fit into <see cref="PartTimeoutSeconds"/>, and then the
/// search fails for everybody. The log of <c>PermitTaskPlacesCache</c> says so; the way out is to split such a permit by its months.
/// </remarks>
public sealed partial class PermitTaskStore
{
    /// <summary>All projects that are still worked on.</summary>
    private const string AllProjects = "FROM (SELECT p.Id, p.PeriodKind FROM doc.Project AS p WHERE p.Status <> @archived) AS pr";

    /// <summary>
    /// The permits, then for each of them only what the rights are decided by. The document that stands for the others is the same for all permits, so the
    /// limits of a reader are asked for few documents. A document with an assignment stands for itself alone: who takes part in it has limits of their own.
    /// Where people work with their own documents, a document that holds the permit is named too: it may be handed over while the one that stands for it stays.
    /// </summary>
    private const string PermitsAndPlaces = """
        SELECT CAST(u.Id AS bigint), u.RegistryDefId, u.Number, u.EndsOn
          FROM @due AS u
         WHERE EXISTS (SELECT 1 FROM @place AS pl WHERE pl.PermitId = u.Id)
         ORDER BY u.EndsOn, u.Number, u.Id;
        SELECT CAST(g.PermitId AS bigint), g.ProjectId, g.PeriodKey, g.ColumnDefId,
               MIN(MIN(g.DocumentId)) OVER (PARTITION BY g.ProjectId, g.TemplateId, g.CreatedByUserId, g.Own),
               g.CreatedByUserId, CASE WHEN g.Own IS NULL THEN 1 ELSE 0 END, g.TemplateId,
               CASE WHEN pr.DocumentAccessMode = @ownerScoped THEN MIN(g.DocumentId) ELSE CAST(0 AS bigint) END
          FROM (SELECT pl.PermitId, pl.PeriodKey, pl.ColumnDefId, d.Id AS DocumentId, d.ProjectId, d.TemplateId, d.CreatedByUserId,
                       CASE WHEN EXISTS (SELECT 1 FROM doc.EditAssignment AS a WHERE a.DocumentId = d.Id) THEN d.Id END AS Own
                  FROM @place AS pl
                  JOIN doc.Document AS d ON d.Id = pl.DocumentId) AS g
          JOIN doc.Project AS pr ON pr.Id = g.ProjectId
         GROUP BY g.PermitId, g.ProjectId, pr.DocumentAccessMode, g.TemplateId, g.CreatedByUserId, g.Own, g.PeriodKey, g.ColumnDefId
        OPTION (RECOMPILE);
        """;

    private static readonly string BatchOfAll = Compose(AllProjects, PermitsAndPlaces);

    /// <summary>
    /// The permits in question with the number of their cells in the months that count, and of their histories: what the batch looks at one by one. The months
    /// are those of its @period.
    /// </summary>
    private const string UsesOfPermits = $"""
        {DuePermits}
        DECLARE @month TABLE (PeriodKey int NOT NULL PRIMARY KEY);
        INSERT @month (PeriodKey)
        SELECT DISTINCT x.PeriodKey
          FROM (SELECT per.PeriodKey, CASE WHEN per.State <> @closed THEN 1 ELSE 0 END AS IsOpen,
                       MIN(per.PeriodKey) OVER (PARTITION BY per.ProjectId, per.PeriodKey / 100) AS FirstOfYear,
                       MAX(CASE WHEN per.State <> @closed THEN 1 ELSE 0 END) OVER (PARTITION BY per.ProjectId, per.PeriodKey / 100) AS IsYearOpen
                  FROM doc.Project AS pr JOIN doc.Period AS per ON per.ProjectId = pr.Id
                 WHERE pr.Status <> @archived) AS x
         WHERE x.IsOpen = 1 OR (x.IsYearOpen = 1 AND x.PeriodKey = x.FirstOfYear);
        SELECT CAST(u.Id AS bigint), c.N + ISNULL(h.N, 0)
          FROM @due AS u
         CROSS APPLY (SELECT COUNT_BIG(*) AS N
                        FROM @month AS m
                       INNER LOOP JOIN doc.CellValue AS cv ON cv.PeriodKey = m.PeriodKey AND cv.ValueRegistryEntryId = u.Id) AS c
          LEFT JOIN (SELECT s.RegistryEntryId, COUNT_BIG(*) AS N FROM doc.PermitSegment AS s GROUP BY s.RegistryEntryId) AS h ON h.RegistryEntryId = u.Id
         ORDER BY u.EndsOn, u.Number, u.Id;
        """;

    /// <summary>The longest a part may take, seconds. It takes some two or three; the rest is for a busy server.</summary>
    private const int PartTimeoutSeconds = 30;

    /// <summary>Cells and histories of a part, about: some two seconds of processor time.</summary>
    internal int CellsOfPart { get; init; } = 50_000;

    /// <summary><see cref="IPermitTaskSearch.SplitAsync"/> on the connection of the context.</summary>
    internal Task<IReadOnlyList<IReadOnlyList<long>>> SplitAsync(PermitTaskQuestion question, CancellationToken ct)
        => ReadAsync(UsesOfPermits, question, only: null, async (reader, token) =>
        {
            var uses = new List<(long Permit, long Uses)>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                uses.Add((reader.GetInt64(0), reader.GetInt64(1)));
            }

            return Share(uses, CellsOfPart);
        }, ct);

    /// <summary><see cref="IPermitTaskSearch.SearchAsync"/> on the connection of the context.</summary>
    internal Task<PermitTaskPart> SearchAsync(PermitTaskQuestion question, IReadOnlyList<long> permits, CancellationToken ct)
        => ReadAsync(BatchOfAll, question, permits, async (reader, token) =>
        {
            var found = new List<PermitTaskPermit>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                found.Add(new PermitTaskPermit(reader.GetInt64(0), reader.GetInt32(1), reader.GetString(2), reader.GetFieldValue<DateOnly>(3), []));
            }

            await reader.NextResultAsync(token).ConfigureAwait(false);
            var places = new List<PermitTaskPartPlace>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                places.Add(new PermitTaskPartPlace(
                    reader.GetInt64(0),
                    new PermitTaskPlaceKind(
                        reader.GetInt32(1), reader.GetInt64(4), Number(reader, 2), Number(reader, 3), reader.GetInt32(5), reader.GetInt32(6) == 1, reader.GetInt64(8)),
                    Number(reader, 7)));
            }

            return new PermitTaskPart(found, places);

            static int? Number(SqlDataReader row, int column) => row.IsDBNull(column) ? null : row.GetInt32(column);
        }, ct);

    /// <summary>Permits one after another until their uses are <paramref name="most"/>; one with more is a part by itself.</summary>
    /// <param name="uses">The permits in their order, with their uses.</param>
    /// <param name="most">Uses of a part.</param>
    internal static IReadOnlyList<IReadOnlyList<long>> Share(IReadOnlyList<(long Permit, long Uses)> uses, long most)
    {
        var parts = new List<List<long>>();
        var filled = 0L;
        foreach (var (permit, count) in uses)
        {
            if (parts.Count == 0 || filled + count > most)
            {
                parts.Add([]);
                filled = 0;
            }

            parts[^1].Add(permit);
            filled += count;
        }

        return parts;
    }

    private Task<T> ReadAsync<T>(
        string text, PermitTaskQuestion question, IReadOnlyList<long>? only, Func<SqlDataReader, CancellationToken, Task<T>> read, CancellationToken ct)
        => db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await db.Database.OpenConnectionAsync(token).ConfigureAwait(false);
            try
            {
                await using var command = ((SqlConnection)db.Database.GetDbConnection()).CreateCommand();
#pragma warning disable CA2100 // One of the two constant texts above.
                command.CommandText = text;
#pragma warning restore CA2100
                command.CommandTimeout = PartTimeoutSeconds;
                command.Parameters.Add("@registries", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(question.RegistryDefIds);
                command.Parameters.Add("@only", SqlDbType.NVarChar, -1).Value = only is null ? DBNull.Value : JsonSerializer.Serialize(only);
                command.Parameters.Add("@most", SqlDbType.Int).Value = int.MaxValue;
                command.Parameters.Add("@today", SqlDbType.Date).Value = question.Today;
                command.Parameters.Add("@lastEnd", SqlDbType.Date).Value = question.LastEnd;
                command.Parameters.AddWithValue("@ownerScoped", (byte)DocumentAccessMode.OwnerScoped);
                command.Parameters.AddRange(Constants());
                await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                return await read(reader, token).ConfigureAwait(false);
            }
            finally
            {
                await db.Database.CloseConnectionAsync().ConfigureAwait(false);
            }
        }, ct);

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
