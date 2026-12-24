using System.Text.Json;
using System.Text.Json.Serialization;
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

    /// <summary>The build of the application whose tries are counted here; another build starts to count again.</summary>
    public string? Build { get; set; }

    /// <summary>All published versions were read; only the failed ones are left.</summary>
    public bool Done { get; set; }

    /// <summary>Template versions.</summary>
    public RegistryUseCompletionPart Templates { get; set; } = new();

    /// <summary>Methodology versions that are not libraries.</summary>
    public RegistryUseCompletionPart Methodologies { get; set; } = new();

    /// <summary>Library versions.</summary>
    public RegistryUseCompletionPart Libraries { get; set; } = new();

    /// <summary>How many versions have no complete record: still to be tried, or given up.</summary>
    [JsonIgnore]
    public int Unread
        => new[] { Templates, Methodologies, Libraries }.Sum(p => p.Failed.Count + p.GivenUp.Count);

    /// <summary>
    /// A build that did not try yet: what another build gave up gets its tries again - the reason may have been its reader.
    /// </summary>
    /// <param name="build">The build that works now.</param>
    public void StartBuild(string build)
    {
        if (string.Equals(Build, build, StringComparison.Ordinal))
        {
            return;
        }

        Build = build;
        foreach (var part in new[] { Templates, Methodologies, Libraries })
        {
            part.Failed.AddRange(part.GivenUp.Keys.Order());
            part.GivenUp.Clear();
            part.Tries.Clear();
        }
    }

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
    /// <summary>Every version up to this id was read, or is in <see cref="Failed"/> or <see cref="GivenUp"/>.</summary>
    public int LastId { get; set; }

    /// <summary>Versions that could not be read or written and are tried again.</summary>
    public List<int> Failed { get; set; } = [];

    /// <summary>How often a version of <see cref="Failed"/> or <see cref="GivenUp"/> failed in this build.</summary>
    public Dictionary<int, int> Tries { get; set; } = [];

    /// <summary>Versions this build does not try any more, each with its name and the reason of the last failure.</summary>
    public Dictionary<int, string> GivenUp { get; set; } = [];
}
