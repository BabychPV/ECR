// src/Ecr.Infrastructure/Jobs/SharedNumberSettings.cs

using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace Ecr.Infrastructure.Jobs;

/// <summary>What the Api has stored about the settings that change numbers.</summary>
/// <param name="Host">Server that stored them.</param>
/// <param name="Values">Value by key.</param>
public sealed record StoredNumberSettings(string Host, IReadOnlyDictionary<string, string> Values);

/// <summary>
/// F433: the settings that change a calculated number are the same in every process that calculates, wherever they are written. The Api stores
/// its effective values when it starts; the worker takes them over its own files and variables.
/// </summary>
public static class SharedNumberSettings
{
    /// <summary>Row of <c>sys_ecr.SystemSetting</c>.</summary>
    public const string RowKey = "Recalculation:SharedSettings";

    /// <summary>Keys that change a number, or which months are calculated.</summary>
    public static readonly IReadOnlyList<string> Keys =
    [
        "Collection:MonthColumnRouting",
        "Calculations:MaxInputCellsPerBinding",
        "Calculations:MaxRowEvaluationSteps",
        "Jobs:Recalculation:LaterMonthsWithoutReadChanges",
        "Jobs:Recalculation:CellChangeSkewSeconds",
    ];

    private const int CommandTimeoutSeconds = 10;

    /// <summary>The effective values of a process; a key without a value is left out.</summary>
    /// <param name="configuration">Configuration.</param>
    public static IReadOnlyDictionary<string, string> Of(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return Keys
            .Select(key => (Key: key, Value: configuration[key]?.Trim()))
            .Where(pair => !string.IsNullOrEmpty(pair.Value))
            .ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Keys whose stored value is another than the one of this process, with both values.</summary>
    /// <param name="stored">Stored values.</param>
    /// <param name="own">Values of this process.</param>
    public static IReadOnlyList<(string Key, string Stored, string? Own)> Differences(
        IReadOnlyDictionary<string, string> stored, IReadOnlyDictionary<string, string> own)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(own);
        return
        [
            .. Keys
                .Where(key => stored.ContainsKey(key) && !string.Equals(stored[key], own.GetValueOrDefault(key), StringComparison.OrdinalIgnoreCase))
                .Select(key => (key, stored[key], own.GetValueOrDefault(key))),
        ];
    }

    /// <summary>Reads the row: one seek by key.</summary>
    /// <param name="connectionString">Database.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>null</c> - no row, or one that cannot be read as settings.</returns>
    public static async Task<StoredNumberSettings?> ReadAsync(string connectionString, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Value FROM sys_ecr.SystemSetting WHERE [Key] = @key;";
        command.CommandTimeout = CommandTimeoutSeconds;
        command.Parameters.Add(new SqlParameter("@key", System.Data.SqlDbType.NVarChar, 100) { Value = RowKey });
        return Parse(await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string);
    }

    /// <summary>Stores the values of this process and tells what was there before.</summary>
    /// <param name="connectionString">Database.</param>
    /// <param name="settings">Server and values.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The row before; <c>null</c> - there was none.</returns>
    public static async Task<StoredNumberSettings?> StoreAsync(string connectionString, StoredNumberSettings settings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            DECLARE @before nvarchar(max) = (SELECT Value FROM sys_ecr.SystemSetting WITH (UPDLOCK, HOLDLOCK) WHERE [Key] = @key);
            UPDATE sys_ecr.SystemSetting SET Value = @value, ModifiedAt = SYSUTCDATETIME(), ModifiedByUserId = NULL WHERE [Key] = @key;
            IF @@ROWCOUNT = 0
                INSERT INTO sys_ecr.SystemSetting ([Key], Value, Description, ModifiedAt, ModifiedByUserId)
                VALUES (@key, @value, N'Settings that change calculated numbers, stored by the Api when it starts; the worker follows them', SYSUTCDATETIME(), NULL);
            COMMIT;
            SELECT @before;
            """;
        command.CommandTimeout = CommandTimeoutSeconds;
        command.Parameters.Add(new SqlParameter("@key", System.Data.SqlDbType.NVarChar, 100) { Value = RowKey });
        command.Parameters.Add(new SqlParameter("@value", System.Data.SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(settings) });
        return Parse(await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string);
    }

    private static StoredNumberSettings? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<StoredNumberSettings>(json) is { Values: { } values } stored
                ? stored with { Values = values.Where(v => Keys.Contains(v.Key, StringComparer.OrdinalIgnoreCase) && v.Value is not null)
                    .ToDictionary(v => v.Key, v => v.Value, StringComparer.OrdinalIgnoreCase) }
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
