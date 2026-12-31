// src/Ecr.Infrastructure/Persistence/MethodologyStore.RunSwitches.cs
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

public sealed partial class MethodologyStore
{
    /// <inheritdoc />
    /// <remarks>
    /// One command: the switches of the methodologies, the position of the switch and the tables that have a permit with a history. The history
    /// is read as the pairs (document, table) of an index, never as its rows.
    /// </remarks>
    public async Task<RunSwitches> ReadRunSwitchesAsync(IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyIds);

        var ids = JsonSerializer.Serialize(methodologyIds.Distinct().Order());
        return await CalculationJobCache.SharedReadAsync("run-switches:" + ids, () => ReadAsync(ids), ct).ConfigureAwait(false);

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
                    SELECT 3, h.DocumentId, h.TableDefId, NULL
                    FROM (SELECT DISTINCT p.DocumentId, p.TableDefId FROM doc.PermitSegment AS p) AS h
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
