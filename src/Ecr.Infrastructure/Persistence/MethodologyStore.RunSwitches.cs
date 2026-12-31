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
    /// One command: the switches of the methodologies, the position of the switch and the tables of the document that have a permit with a history.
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
        var givesReason = await CalculationJobCache
            .SharedReadAsync("run-switches:hidden-gives-reason", () => Task.FromResult(read.HiddenOwners.GivesReason), ct)
            .ConfigureAwait(false);
        return read with { HiddenOwners = read.HiddenOwners with { GivesReason = givesReason } };

        async Task<RunSwitches> ReadAsync(string asked)
        {
            var rows = await db.Database
                .SqlQuery<RunSwitchRow>($"""
                    SELECT CAST(1 AS int) AS Kind, CAST(m.Id AS bigint) AS Id, CAST(NULL AS int) AS TableDefId, CAST(NULL AS nvarchar(100)) AS Value
                    FROM calc.Methodology AS m
                    WHERE m.TraceSteps = 1 AND m.Id IN (SELECT CAST(q.value AS int) FROM OPENJSON({asked}) AS q)
                    UNION ALL
                    SELECT 2, 0, NULL, CAST(s.Value AS nvarchar(100))
                    FROM sys_ecr.SystemSetting AS s WHERE s.[Key] = {HiddenOwnerRules.SettingKey}
                    UNION ALL
                    SELECT 3, h.DocumentId, NULL, NULL
                    FROM (SELECT TOP (1) p.DocumentId FROM doc.PermitSegment AS p
                          WHERE p.DocumentId = {documentId} AND p.HeaderFieldDefId IS NOT NULL) AS h
                    UNION ALL
                    SELECT 3, h.DocumentId, h.TableDefId, NULL
                    FROM (SELECT DISTINCT p.DocumentId, p.TableDefId FROM doc.PermitSegment AS p
                          WHERE p.DocumentId = {documentId} AND p.TableDefId IS NOT NULL) AS h
                    """)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            return new RunSwitches(
                [.. rows.Where(r => r.Kind == 1).Select(r => (int)r.Id)],
                new HiddenOwnerRules(
                    rows.Any(r => r.Kind == 2 && string.Equals(r.Value?.Trim(), "true", StringComparison.OrdinalIgnoreCase)),
                    rows.Where(r => r.Kind == 3).Select(r => (r.Id, r.TableDefId)).ToHashSet()));
        }
    }

    private sealed record RunSwitchRow(int Kind, long Id, int? TableDefId, string? Value);
}
