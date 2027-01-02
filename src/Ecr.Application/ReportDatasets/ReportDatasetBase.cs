using System.Globalization;
using Ecr.Domain.Entities.ReportDatasets;

namespace Ecr.Application.ReportDatasets;

/// <summary>Level of the gas composition one row of a source is about; the registries of the levels are found by their roles.</summary>
public enum DatasetGasLevel : byte
{
    /// <summary>One row is one flow.</summary>
    Flow = 0,

    /// <summary>One row is one variant of a flow.</summary>
    Variant = 1,

    /// <summary>One row is one component of a variant.</summary>
    Component = 2,
}

/// <summary>The answer of the author to "drafts" and to "not in force". There is no default: without an answer the source is not complete.</summary>
public enum DatasetRowsAnswer : byte
{
    /// <summary>Such rows do not come.</summary>
    LeaveOut = 0,

    /// <summary>Such rows come; a column of the view says what they are.</summary>
    Show = 1,
}

/// <summary>The day "in force" is asked for.</summary>
public enum DatasetInForceDay : byte
{
    /// <summary>The calendar day of the database server at the moment of the query.</summary>
    Today = 0,

    /// <summary>One day: <see cref="DatasetBaseSpec.InForceFrom"/>.</summary>
    Date = 1,

    /// <summary>In force on any day from <see cref="DatasetBaseSpec.InForceFrom"/> to <see cref="DatasetBaseSpec.InForceTo"/>, both included.</summary>
    Range = 2,
}

/// <summary>How a permit or an entry, which has no month, stands in the dataset.</summary>
public enum DatasetBaseTime : byte
{
    /// <summary>One row, without a month.</summary>
    AsIs = 0,

    /// <summary>One row for every month in force, from the first to the last month of the source.</summary>
    EachMonth = 1,
}

/// <summary>What a source starts from when it is not a table of a document or a calculation: by codes, the gas composition by its level.</summary>
/// <param name="PermitType">Code of the permit type; for a permit and a table of a permit.</param>
/// <param name="Table">Code of the table of the permit type.</param>
/// <param name="Registry">Code of the registry.</param>
/// <param name="GasLevel">Level of the gas composition.</param>
/// <param name="Drafts">What to do with drafts; asked of the owner of a row too. <c>null</c> - not answered.</param>
/// <param name="NotInForce">What to do with rows that are not in force; asked of the owner too. <c>null</c> - not answered.</param>
/// <param name="InForce">The day "in force" is asked for; needed when the rows not in force are left out.</param>
/// <param name="InForceFrom">The day, or the first day of the range.</param>
/// <param name="InForceTo">The last day of the range, included.</param>
/// <param name="Time">One row as it is (also when <c>null</c>) or one row for every month in force.</param>
public sealed record DatasetBaseSpec(
    string? PermitType = null,
    string? Table = null,
    string? Registry = null,
    DatasetGasLevel? GasLevel = null,
    DatasetRowsAnswer? Drafts = null,
    DatasetRowsAnswer? NotInForce = null,
    DatasetInForceDay? InForce = null,
    DateOnly? InForceFrom = null,
    DateOnly? InForceTo = null,
    DatasetBaseTime? Time = null)
{
    /// <summary>The same description with codes as they are kept: without spaces around them, like the codes of a template and a calculation.</summary>
    /// <returns>The description to keep.</returns>
    public DatasetBaseSpec WithTrimmedCodes()
        => this with { PermitType = PermitType?.Trim(), Table = Table?.Trim(), Registry = Registry?.Trim() };
}

/// <summary>The rules of a source that starts from a permit, a registry or the gas composition (F399).</summary>
internal static class ReportDatasetBaseRules
{
    private const int MaxCodeLength = 100;

    /// <summary>Whether the source is of a shape with a base.</summary>
    public static bool IsBase(DatasetSourceSpec source) => ReportDatasetSource.HasBase(source.Shape);

    /// <summary>
    /// What a draft may not be saved with: two starts in one source, a start that is not named, months for rows without a month. The answers of the author
    /// may wait: <see cref="Check"/> asks for them. A source of a template table or a calculation is only checked for a start that is not its own.
    /// </summary>
    /// <returns>The refusal, or <c>null</c>.</returns>
    public static DatasetDiagnostic? NotStorable(DatasetSourceSpec source, int ordinal)
    {
        var start = source.Base;
        if (!IsBase(source))
        {
            return start is null ? null : Mixed(ordinal);
        }

        if (!string.IsNullOrEmpty(source.TemplateCode) || !string.IsNullOrEmpty(source.SheetCode) || !string.IsNullOrEmpty(source.TableCode)
            || source.CalcSubjectCode is not null || source.TemplateVersions is { Count: > 0 })
        {
            return Mixed(ordinal);
        }

        var named = start is not null && source.Shape switch
        {
            ReportDatasetSourceShape.Permit => Code(start.PermitType) && start is { Table: null, Registry: null, GasLevel: null },
            ReportDatasetSourceShape.PermitTable => Code(start.PermitType) && Code(start.Table) && start is { Registry: null, GasLevel: null },
            ReportDatasetSourceShape.Registry => Code(start.Registry) && start is { PermitType: null, Table: null, GasLevel: null },
            _ => start.GasLevel is { } level && Enum.IsDefined(level) && start is { PermitType: null, Table: null, Registry: null },
        };
        if (!named)
        {
            return Error(
                "rds.check.baseSource",
                $"Source {ordinal}: choose what it starts from - a permit type, a table of a permit type, a registry or a level of the gas "
                + "composition - and only that.",
                ordinal);
        }

        return start!.Time != DatasetBaseTime.EachMonth && (source.FromYearMonth is not null || source.ToYearMonth is not null)
            ? Error(
                "rds.check.baseMonthBounds",
                $"Source {ordinal}: its rows have no month, so months cannot be its bounds and the rows would vanish. Clear the months and limit "
                + "the rows by the days they are in force.",
                ordinal)
            : null;
    }

    /// <summary>What such a source still needs before it can be published, and what its reader has to know.</summary>
    /// <returns><c>false</c> - it is not known what the source starts from, so there is nothing more to check.</returns>
    public static bool Check(DatasetSourceSpec source, int ordinal, List<DatasetDiagnostic> result)
    {
        if (NotStorable(source, ordinal) is { } refused)
        {
            result.Add(refused);
            if (refused.MessageKey != "rds.check.baseMonthBounds")
            {
                return false;
            }
        }

        var start = source.Base!;
        if (start.Drafts is not { } drafts || !Enum.IsDefined(drafts))
        {
            result.Add(Error("rds.check.baseDrafts", $"Source {ordinal}: say whether drafts are left out or shown.", ordinal));
        }
        else if (drafts == DatasetRowsAnswer.Show)
        {
            result.Add(new DatasetDiagnostic(
                DatasetDiagnosticLevel.Warning,
                "rds.check.baseDraftsShown",
                $"Source {ordinal}: it shows drafts. Once the dataset is published, every reader of its reports sees them.",
                ordinal));
        }

        if (start.NotInForce is not { } notInForce || !Enum.IsDefined(notInForce))
        {
            result.Add(Error("rds.check.baseNotInForce", $"Source {ordinal}: say whether rows not in force are left out or shown.", ordinal));
        }
        else if (notInForce == DatasetRowsAnswer.LeaveOut && start.Time != DatasetBaseTime.EachMonth && !HasDay(start))
        {
            result.Add(Error(
                "rds.check.baseInForceDay",
                $"Source {ordinal}: rows not in force are left out, but not on which day. Choose today, a date, or a first and a last day in order.",
                ordinal));
        }

        if (start.Time is { } time && time != DatasetBaseTime.AsIs)
        {
            result.Add(Error(
                "rds.check.baseMonthForm",
                $"Source {ordinal}: one row for every month in force is not available in this version. Take one row as it is.",
                ordinal));
        }

        foreach (var (code, map) in source.Map ?? new Dictionary<string, DatasetMapSpec>())
        {
            if (map.Kind == ReportDatasetMapKind.Service && map.Service is not null && DatasetMapSpec.ServiceValues.Contains(map.Service, StringComparer.Ordinal))
            {
                result.Add(Error(
                    "rds.check.baseService",
                    $"Source {ordinal}, column '{code}': '{map.Service}' comes from a document, and these rows have none. Take a field of the source "
                    + "or leave the column empty.",
                    ordinal, code, ("service", map.Service)));
            }
        }

        result.Add(new DatasetDiagnostic(
            DatasetDiagnosticLevel.Info,
            "rds.check.baseNoProject",
            $"Source {ordinal}: its rows belong to no project and no month and have no status of a sheet and no archive mark. A report that filters by "
            + "one of these does not show them.",
            ordinal));
        return true;
    }

    /// <summary>
    /// The reference view a source starts from, named as a join by it would be; <c>null</c> - not such a source, or its codes are not set. A level of the gas
    /// composition is the registry with its role (<paramref name="gasLevels"/>); without one the code is empty: there is nothing of that name to read.
    /// </summary>
    public static (ReportDatasetJoinKind Kind, string Code, string? Table)? ViewOf(
        DatasetSourceSpec source, IReadOnlyDictionary<DatasetGasLevel, string> gasLevels)
    {
        var (type, table, registry) = (source.Base?.PermitType?.Trim(), source.Base?.Table?.Trim(), source.Base?.Registry?.Trim());
        return source.Shape switch
        {
            ReportDatasetSourceShape.Permit when !string.IsNullOrEmpty(type) => (ReportDatasetJoinKind.PermitHeader, type, null),
            ReportDatasetSourceShape.PermitTable when !string.IsNullOrEmpty(type) && !string.IsNullOrEmpty(table) => (ReportDatasetJoinKind.PermitTable, type, table),
            ReportDatasetSourceShape.Registry when !string.IsNullOrEmpty(registry) => (ReportDatasetJoinKind.Registry, registry, null),
            ReportDatasetSourceShape.GasComposition when source.Base?.GasLevel is { } level
                => (ReportDatasetJoinKind.Registry, gasLevels.GetValueOrDefault(level, string.Empty), null),
            _ => null,
        };
    }

    /// <summary>Whether the description has a source of the gas composition, so the registries of its levels are worth asking for.</summary>
    public static bool AsksGas(ReportDatasetSpec spec) => (spec.Sources ?? []).Any(s => s.Shape == ReportDatasetSourceShape.GasComposition);

    /// <summary>The refusal of a question about columns that names a source with a base by its shape alone.</summary>
    public static DatasetDiagnostic NotBuilt(int ordinal)
        => Error(
            "rds.check.baseNotBuilt",
            $"Source {ordinal}: ask for the columns of what it starts from: a permit type, a table of a permit type or a registry.",
            ordinal);

    /// <summary>There are no rows of this permit type for the reader; the answer doesn't say more than that.</summary>
    public static DatasetDiagnostic PermitTypeMissing(int ordinal, string permitType)
        => Error(
            "rds.check.permitTypeMissing",
            $"Source {ordinal}: there are no rows of permit type '{permitType}' to read. Check the code, that the type is published, and that you "
            + "may view its permits; then check the dataset again.",
            ordinal, parameters: ("type", permitType));

    /// <summary>The same answer for the base of a source, whatever it starts from.</summary>
    public static DatasetDiagnostic BaseMissing(DatasetSourceSpec source, int ordinal)
        => source.Shape == ReportDatasetSourceShape.GasComposition
            ? Error(
                "rds.check.gasMissing",
                $"Source {ordinal}: there is no gas composition to read. Check that it is set up on the page 'Gas composition' and that you may view its "
                + "registries; then check the dataset again.",
                ordinal)
            : source.Shape == ReportDatasetSourceShape.Registry
            ? Error(
                "rds.check.registryMissing",
                $"Source {ordinal}: there are no entries of registry '{source.Base?.Registry?.Trim()}' to read. Check the code and that you may view the "
                + "registry; then check the dataset again.",
                ordinal, parameters: ("registry", source.Base?.Registry?.Trim() ?? string.Empty))
            : PermitTypeMissing(ordinal, string.Join(" / ", new[] { source.Base?.PermitType?.Trim(), source.Base?.Table?.Trim() }.Where(c => !string.IsNullOrEmpty(c))));

    /// <summary>There is nothing to join for the reader; the answer doesn't say more than that.</summary>
    public static DatasetDiagnostic JoinTargetMissing(int ordinal, string alias)
        => Error(
            "rds.check.joinTargetMissing",
            $"Source {ordinal}, join '{alias}': there are no entries to join. Check the code, that the permit type is published, and that you may view "
            + "the entries; then check the dataset again.",
            ordinal, parameters: ("join", alias));

    /// <summary>Two published codes give one name of a view, so the rows could be of either.</summary>
    public static DatasetDiagnostic ViewShared(string? permitType, int ordinal)
        => Error(
            "rds.check.permitViewShared",
            $"Source {ordinal}: the code of permit type '{permitType?.Trim()}' or of its table differs from another one only in signs that a "
            + "name of a view cannot have, so its rows could be those of the other. Give one of the permit types or tables another code, then check again.",
            ordinal, parameters: ("type", permitType?.Trim() ?? string.Empty));

    /// <summary>A key of a join that only a document has.</summary>
    public static DatasetDiagnostic JoinNeedsDocument(int ordinal, string alias)
        => Error(
            "rds.check.baseJoin",
            $"Source {ordinal}, join '{alias}': it needs a document, and these rows have none. Join a permit or a registry by a field of the "
            + "row, without 'permit valid at period end'.",
            ordinal, parameters: ("join", alias));

    /// <summary>A source that continues another needs months on both sides.</summary>
    public static DatasetDiagnostic CannotSucceed(int ordinal, int previous)
        => Error(
            "rds.check.baseSucceeds",
            $"Source {ordinal} continues source {previous}, but a source without months can neither continue another nor be continued. Clear "
            + "'continues'.",
            ordinal, parameters: ("prev", previous.ToString(CultureInfo.InvariantCulture)));

    private static bool HasDay(DatasetBaseSpec start) => start.InForce switch
    {
        DatasetInForceDay.Today => true,
        DatasetInForceDay.Date => start.InForceFrom is not null,
        DatasetInForceDay.Range => start.InForceFrom is { } from && start.InForceTo is { } to && from <= to,
        _ => false,
    };

    private static bool Code(string? code) => !string.IsNullOrWhiteSpace(code) && code.Length <= MaxCodeLength;

    private static DatasetDiagnostic Mixed(int ordinal)
        => Error(
            "rds.check.baseMixed",
            $"Source {ordinal}: it describes two starts at once. Keep one: a template table, a calculation, or a permit, a registry or the "
            + "gas composition.",
            ordinal);

    private static DatasetDiagnostic Error(string key, string message, int ordinal, string? column = null, params (string Key, string Value)[] parameters)
        => new(DatasetDiagnosticLevel.Error, key, message, ordinal, column, parameters.Length == 0 ? null : parameters.ToDictionary(p => p.Key, p => p.Value));
}
