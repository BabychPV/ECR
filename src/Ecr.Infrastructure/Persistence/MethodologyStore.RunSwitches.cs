// src/Ecr.Infrastructure/Persistence/MethodologyStore.RunSwitches.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

public sealed partial class MethodologyStore
{
    /// <inheritdoc />
    /// <remarks>
    /// One command: the switches of the methodologies, the position of the switch and the first change of each permit of the document that changes.
    /// Each filtered index of the history is sought by the document; the history of other documents is not read.
    /// </remarks>
    public async Task<RunSwitches> ReadRunSwitchesAsync(long documentId, IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyIds);

        var ids = JsonSerializer.Serialize(methodologyIds.Distinct().Order());
        var read = await CalculationJobCache
            .SharedReadAsync(string.Create(CultureInfo.InvariantCulture, $"run-switches:{documentId}:{ids}"), () => ReadAsync(ids), ct)
            .ConfigureAwait(false);

        // The first answer stays for the whole job: its months may ask with other methodologies, after the switch was turned.
        var givesReason = await OfJobAsync(read.HiddenOwners.GivesReason, ct).ConfigureAwait(false);
        return read with { HiddenOwners = read.HiddenOwners with { GivesReason = givesReason } };

        async Task<RunSwitches> ReadAsync(string asked)
        {
            var rows = await db.Database
                .SqlQuery<RunSwitchRow>($"""
                    SELECT CAST(1 AS int) AS Kind, CAST(m.Id AS bigint) AS Id, CAST(NULL AS int) AS TableDefId, CAST(NULL AS nvarchar(100)) AS Value, CAST(NULL AS date) AS ChangesFrom
                    FROM calc.Methodology AS m
                    WHERE m.TraceSteps = 1 AND m.Id IN (SELECT CAST(q.value AS int) FROM OPENJSON({asked}) AS q)
                    UNION ALL
                    SELECT 2, 0, NULL, CAST(s.Value AS nvarchar(100)), NULL
                    FROM sys_ecr.SystemSetting AS s WHERE s.[Key] = {HiddenOwnerRules.SettingKey}
                    UNION ALL
                    SELECT 3, 0, NULL, NULL, MIN(p.ValidFrom) FROM doc.PermitSegment AS p
                    WHERE p.DocumentId = {documentId} AND p.HeaderFieldDefId IS NOT NULL
                    UNION ALL
                    SELECT 4, 0, p.TableDefId, p.RowKey, MIN(p.ValidFrom) FROM doc.PermitSegment AS p
                    WHERE p.DocumentId = {documentId} AND p.TableDefId IS NOT NULL
                    GROUP BY p.TableDefId, p.RowKey
                    """)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            return new RunSwitches(
                [.. rows.Where(r => r.Kind == 1).Select(r => (int)r.Id)],
                new HiddenOwnerRules(
                    HiddenOwnerRules.IsOn(rows.Find(r => r.Kind == 2)?.Value),
                    new PermitHistoryStarts(
                        rows.Find(r => r.Kind == 3)?.ChangesFrom,
                        rows.Where(r => r.Kind == 4).ToDictionary(r => (r.TableDefId!.Value, r.Value!), r => r.ChangesFrom!.Value))));
        }
    }

    /// <summary>The position of the switch the job works with: the first one it has read.</summary>
    /// <param name="read">The position just read.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static Task<bool> OfJobAsync(bool read, CancellationToken ct)
        => CalculationJobCache.SharedReadAsync("run-switches:hidden-gives-reason", () => Task.FromResult(read), ct);

    private sealed record RunSwitchRow(int Kind, long Id, int? TableDefId, string? Value, DateOnly? ChangesFrom);
}
