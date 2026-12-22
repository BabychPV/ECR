using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// How far <c>RegistryUseCompletionBackfill</c> is: one row of <c>sys_ecr.SystemSetting</c>, JSON. Deleting the row makes the next
/// start read every published version again; it adds only what is missing.
/// </summary>
internal sealed class RegistryUseCompletionState
{
    /// <summary>Key of the setting.</summary>
    public const string Key = "Registry.UseCompletion";

    /// <summary>Revision of the rule this state belongs to.</summary>
    public int Revision { get; set; }

    /// <summary>All published versions were read; only the failed ones are left.</summary>
    public bool Done { get; set; }

    /// <summary>Template versions.</summary>
    public RegistryUseCompletionPart Templates { get; set; } = new();

    /// <summary>Methodology versions that are not libraries.</summary>
    public RegistryUseCompletionPart Methodologies { get; set; } = new();

    /// <summary>Library versions.</summary>
    public RegistryUseCompletionPart Libraries { get; set; } = new();

    /// <summary>The saved state; <c>null</c> - none, or its text is damaged: then everything is read again.</summary>
    public static async Task<RegistryUseCompletionState?> ReadAsync(EcrDbContext db, string key, CancellationToken ct)
    {
        var text = await db.Database
            .SqlQuery<string>($"SELECT s.Value AS Value FROM sys_ecr.SystemSetting AS s WHERE s.[Key] = {key}")
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<RegistryUseCompletionState>(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Saves the state in the current transaction, if there is one.</summary>
    public Task SaveAsync(EcrDbContext db, string key, CancellationToken ct)
    {
        var value = JsonSerializer.Serialize(this);
        const string description = "Progress of the start-up step that records which registries the published versions read";
        return db.Database.ExecuteSqlAsync(
            $"""
            UPDATE sys_ecr.SystemSetting WITH (UPDLOCK, HOLDLOCK)
               SET Value = {value}, ModifiedAt = SYSUTCDATETIME(), ModifiedByUserId = NULL
             WHERE [Key] = {key};
            IF @@ROWCOUNT = 0
                INSERT INTO sys_ecr.SystemSetting ([Key], Value, Description, ModifiedAt, ModifiedByUserId)
                VALUES ({key}, {value}, {description}, SYSUTCDATETIME(), NULL);
            """,
            ct);
    }
}

/// <summary>Versions of one kind.</summary>
internal sealed class RegistryUseCompletionPart
{
    /// <summary>Every version up to this id was read, or is in <see cref="Failed"/>.</summary>
    public int LastId { get; set; }

    /// <summary>Versions that could not be read or written.</summary>
    public List<int> Failed { get; set; } = [];
}
