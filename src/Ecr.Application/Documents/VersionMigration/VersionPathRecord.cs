using System.Text.Json;
using System.Text.Json.Serialization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;

namespace Ecr.Application.Documents.VersionMigration;

/// <summary>
/// F187: the path of a project through the versions of a template, one immutable record of <c>aud.StructureChange</c> for each finished move. The kept
/// renames (<c>cfg.ColumnRename</c>) do not say in which order the moves were made, nor that a project came back; this does. Ids of the template only,
/// no number of a person and no code. Written in the transaction of the move, so a move that fails leaves none.
/// </summary>
/// <param name="TemplateId">The template that moved: a project may have several.</param>
/// <param name="FromVersionId">The version before.</param>
/// <param name="ToVersionId">The version after.</param>
/// <param name="FromPeriodKey">The first month that moved; <c>0</c> - the whole project.</param>
/// <param name="Since">
/// Since when nothing is unknown about the version before (UTC): the time of the record before this one, when they join; the smallest time - the project had
/// made no rename at all until now; <c>null</c> - there were moves without a record.
/// </param>
/// <param name="RenameCount">How many renames of the project in this template there are after the move. Others later - moves without a record.</param>
/// <param name="IsCut">The move had more pairs than <see cref="MaxPairs"/>: they are not here, and the record joins nothing.</param>
/// <param name="Columns">The renames of this very move: old and new column.</param>
/// <param name="Months">A move to months in columns: old column, month, column of the month.</param>
/// <param name="Tables">The tables: before and after.</param>
public sealed record VersionPathRecord(
    int TemplateId, int FromVersionId, int ToVersionId, int FromPeriodKey, DateTime? Since, int RenameCount, bool IsCut,
    IReadOnlyList<int[]> Columns, IReadOnlyList<int[]> Months, IReadOnlyList<int[]> Tables)
{
    /// <summary>Type of the record in the journal; the entity is the project.</summary>
    public const string EntityType = "Project.VersionPath";

    /// <summary>Operation of the record in the journal.</summary>
    public const string Operation = "VersionPathKept";

    /// <summary>The most pairs one record keeps, some 700 KB. The largest known template has about 5,000.</summary>
    public const int MaxPairs = 20_000;

    /// <summary>As much of the text as holds everything before the pairs, some 230 characters.</summary>
    public const int HeadLength = 400;

    /// <summary>Key of the line a person reads about the record.</summary>
    public const string LineKey = "audit.reason.versionPath";

    /// <summary>The same for a record without its pairs.</summary>
    public const string CutLineKey = "audit.reason.versionPathCut";

    private const string FirstPairs = "\"columns\":";

    /// <summary>The move did more than carry columns over by their codes. ⛔ Written first: it is read without the pairs (<see cref="ReadHead"/>).</summary>
    [JsonPropertyOrder(-1)]
    public bool ChangesColumns => Columns.Count > 0 || Months.Count > 0;

    /// <summary>Whether the pairs of a move fit into its record.</summary>
    /// <param name="plan">The move.</param>
    public static bool Fits(VersionMigrationPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        return plan.ColumnRenames.Count + plan.MonthColumns.Count + plan.Tables.Count <= MaxPairs;
    }

    /// <summary>Record of a move that is being finished.</summary>
    /// <param name="now">The moment.</param>
    /// <param name="projectId">Project.</param>
    /// <param name="start">What was known before the move.</param>
    /// <param name="fromVersionId">The version before.</param>
    /// <param name="toVersionId">The version after.</param>
    /// <param name="toVersion">Its number, as people know it.</param>
    /// <param name="plan">The move.</param>
    /// <param name="renameCount">The renames of the project after it.</param>
    /// <param name="userId">Who moves it.</param>
    /// <param name="correlationId">Correlation of the request.</param>
    /// <remarks>
    /// ⚠ The version of the record stays 0: with a version the nightly calculation would take the record for a change of the structure of every
    /// document on it. The move puts its own calculations into the queue.
    /// The text of the record is for the system. A person reads the line in its reason: the page and the file of the journal leave the text out.
    /// </remarks>
    public static StructureChangeRecord For(
        DateTime now, int projectId, VersionPathStart start, int fromVersionId, int toVersionId, string toVersion, VersionMigrationPlan plan, int renameCount,
        int userId, string? correlationId)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(plan);

        var fits = Fits(plan);
        var record = new VersionPathRecord(
            start.TemplateId, fromVersionId, toVersionId, plan.FromPeriodKey, start.Since, renameCount, IsCut: !fits,
            fits ? [.. plan.ColumnRenames.Select(r => new[] { r.FromColumnDefId, r.ToColumnDefId })] : [],
            fits ? [.. plan.MonthColumns.Select(c => new[] { c.SourceColumnDefId, c.MonthNumber, c.TargetColumnDefId })] : [],
            fits ? [.. plan.Tables.Select(t => new[] { t.Key, t.Value })] : []);

        return new StructureChangeRecord(
            now, TemplateVersionId: 0, EntityType: EntityType, EntityId: projectId, ChangeClass.Guarded, Operation: Operation,
            OldJson: null, NewJson: JsonSerializer.Serialize(record, JsonSerializerOptions.Web),
            ChangeReason: StoredMessage.Encode(
                fits ? LineKey : CutLineKey, ("from", start.Version), ("to", toVersion), ("columns", plan.ColumnRenames.Count),
                ("months", plan.MonthColumns.Select(c => c.SourceColumnDefId).Distinct().Count())),
            userId, correlationId);
    }

    /// <summary>
    /// Everything but the pairs, from the first <see cref="HeadLength"/> characters of the text; <c>null</c> - it has another shape.
    /// </summary>
    /// <param name="start">The beginning of <c>NewJson</c>.</param>
    /// <returns>The record with empty lists, and <see cref="ChangesColumns"/> of the whole one.</returns>
    public static (VersionPathRecord Record, bool ChangesColumns)? ReadHead(string? start)
    {
        var end = start?.IndexOf(FirstPairs, StringComparison.Ordinal) ?? -1;
        if (end < 0)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<Head>($"{start![..end].TrimEnd(',')}}}", JsonSerializerOptions.Web) is { } head
                ? (new VersionPathRecord(
                       head.TemplateId, head.FromVersionId, head.ToVersionId, head.FromPeriodKey, head.Since, head.RenameCount, head.IsCut, [], [], []),
                   head.ChangesColumns ?? true)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Reads a record back; <c>null</c> - its text has another shape.</summary>
    /// <param name="json"><c>NewJson</c> of the journal.</param>
    public static VersionPathRecord? Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            var record = JsonSerializer.Deserialize<VersionPathRecord>(json, JsonSerializerOptions.Web);
            return record is { Columns: not null, Months: not null, Tables: not null }
                   && record.Columns.All(c => c is { Length: 2 }) && record.Months.All(c => c is { Length: 3 }) && record.Tables.All(t => t is { Length: 2 })
                ? record
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record Head(
        bool? ChangesColumns, int TemplateId, int FromVersionId, int ToVersionId, int FromPeriodKey, DateTime? Since, int RenameCount, bool IsCut);
}
