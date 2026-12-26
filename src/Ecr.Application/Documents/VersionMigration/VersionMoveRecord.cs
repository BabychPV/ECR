using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;

namespace Ecr.Application.Documents.VersionMigration;

/// <summary>
/// F191: what the journal keeps of one finished move of a project to another version of the template: from which version to which, from which
/// month, and the columns whose typed numbers the next load may replace. One immutable record of <c>aud.StructureChange</c> a move, written in the
/// transaction of the move, so a move that fails leaves none.
/// </summary>
/// <param name="TemplateId">The template that moved: a project may have several.</param>
/// <param name="IsMain">It is the main template of the project (its documents have no template of their own).</param>
/// <param name="FromVersion">Number of the version before.</param>
/// <param name="ToVersion">Number of the version after.</param>
/// <param name="FromPeriodKey">The first month that moved; <c>0</c> - the whole project.</param>
/// <param name="TypedColumns"><c>SHEET.TABLE.COLUMN</c>, "old → new" where the move changed the code; at most <see cref="MaxColumns"/>.</param>
/// <param name="TypedColumnCount">How many there were, the ones not kept here included.</param>
public sealed record VersionMoveRecord(
    int TemplateId, bool IsMain, string FromVersion, string ToVersion, int FromPeriodKey, IReadOnlyList<string> TypedColumns, int TypedColumnCount)
{
    /// <summary>Type of the record in the journal; the entity is the project.</summary>
    public const string EntityType = "Project.VersionMove";

    /// <summary>Operation of the record in the journal.</summary>
    public const string Operation = "VersionMoved";

    /// <summary>The most columns one record names; the count says when there were more, and the security event of the move keeps all.</summary>
    public const int MaxColumns = 100;

    private const string Arrow = " \u2192 ";

    /// <summary>Record of a move that is being finished.</summary>
    /// <param name="now">The moment.</param>
    /// <param name="projectId">Project.</param>
    /// <param name="templateId">Template that moves.</param>
    /// <param name="isMain">The main template of the project.</param>
    /// <param name="report">Report of the move.</param>
    /// <param name="fromPeriodKey">The first month that moves; <c>0</c> - the whole project.</param>
    /// <param name="userId">Who moves it.</param>
    /// <param name="correlationId">Correlation of the request.</param>
    /// <remarks>
    /// ⚠ The version of the record stays 0: with a version the nightly calculation would take the record for a change of the structure of every
    /// document on it. The move puts its own calculations into the queue.
    /// </remarks>
    public static StructureChangeRecord For(
        DateTime now, int projectId, int templateId, bool isMain, DocumentVersionMigrationDto report, int fromPeriodKey, int userId, string? correlationId)
    {
        ArgumentNullException.ThrowIfNull(report);

        var typed = report.TypedColumns ?? [];
        var record = new VersionMoveRecord(
            templateId, isMain, report.FromVersion, report.ToVersion, fromPeriodKey, [.. typed.Take(MaxColumns)], typed.Count);

        return new StructureChangeRecord(
            now, TemplateVersionId: 0, EntityType: EntityType, EntityId: projectId, ChangeClass.Guarded, Operation: Operation,
            OldJson: null, NewJson: JsonSerializer.Serialize(record, JsonSerializerOptions.Web), ChangeReason: null, userId, correlationId);
    }

    /// <summary>Reads a record back; <c>null</c> - it is not one (another shape), so it is not shown.</summary>
    /// <param name="json"><c>NewJson</c> of the journal.</param>
    public static VersionMoveRecord? Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<VersionMoveRecord>(json, JsonSerializerOptions.Web) is { FromVersion: not null, ToVersion: not null } record
                ? record with { TypedColumns = record.TypedColumns ?? [] }
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The addresses a kept name consists of: one, or the old and the new one.</summary>
    /// <param name="column">One of <see cref="TypedColumns"/>.</param>
    public static IReadOnlyList<string> AddressesOf(string column)
    {
        ArgumentNullException.ThrowIfNull(column);

        return column.Split(Arrow, StringSplitOptions.RemoveEmptyEntries);
    }
}
