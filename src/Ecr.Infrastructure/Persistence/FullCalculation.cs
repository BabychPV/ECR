using System.Globalization;
using System.Runtime.CompilerServices;
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Calculations;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// The one place that says since when a run of calculations vouches for the whole month of its document. A partial run never does.
/// </summary>
/// <remarks>
/// <para>
/// There are two readings, because a run may not say whether it was full, and the two users pay differently for a mistake.
/// <see cref="Since"/> is strict: unknown is <c>NULL</c>. It is for the opened months, where the wrong answer it prefers is one more
/// calculation. <see cref="SinceOrAssumed"/> is lenient: it always has a moment and never reads the scope. It is for the staleness marks:
/// the strict one would mark every month whose run recorded no scope.
/// </para>
/// <para>
/// <c>FullAsOfUtc</c> answers for every run from after the column (<see cref="PartialRunInheritance"/> fills it): a full run has its own
/// start, a partial one the moment it took over. The rest is for runs from before the column.
/// </para>
/// <para>
/// Full is a run that recorded the scope <see cref="ModuleProfile.DocumentInputsScope"/>. A run of one sheet is not full: the other
/// sheets keep their old numbers. A run without a recorded scope (before the scope was recorded, a reader pass, a run of a whole
/// project) is unknown.
/// </para>
/// <para>
/// ⚠ A document run skips approved sheets and does not record that, so the scope does not know it. The caller of the strict reading
/// covers it: a sheet returned to work brings the time of its approval (<see cref="Ecr.Application.Ports.ReturnedSheet"/>). The lenient
/// reading needs nothing: such a run carried the approved results over and has <c>InputsAsOfUtc</c>.
/// </para>
/// </remarks>
internal static class FullCalculation
{
    /// <summary>Strict, SQL: since when the month is calculated in full, <c>NULL</c> - not known.</summary>
    /// <param name="run">
    /// Alias of <c>calc.CalculationRun</c> in the statement. It goes into the text of the statement: a constant of the code only,
    /// never a value.
    /// </param>
    public static string Since(string run) => $"""
        COALESCE({run}.FullAsOfUtc, CASE WHEN {Scope(run)} = {WholeDocument} THEN {run}.StartedAt END)
        """;

    /// <summary>
    /// SQL expression: the start of the run if it calculated this sheet - it was full or a run of this very sheet - otherwise <c>NULL</c>.
    /// ⚠ The sheets a document run left out as approved are not recorded in it: the caller looks at the approval.
    /// </summary>
    /// <param name="run">Alias of <c>calc.CalculationRun</c>, as in <see cref="Since"/>.</param>
    /// <param name="sheetDefId">Sheet as it is written in the statement.</param>
    public static string SinceOfSheet(string run, string sheetDefId)
        => $"CASE WHEN {Scope(run)} IN ({WholeDocument}, CONCAT(N'{ModuleProfile.OneSheet}', {sheetDefId})) THEN {run}.StartedAt END";

    /// <summary>
    /// SQL condition: the run calculated one sheet only. What reads that sheet elsewhere holds the numbers of before it. ⚠ Not met by a run that
    /// recorded no scope.
    /// </summary>
    /// <param name="run">Alias of <c>calc.CalculationRun</c>, as in <see cref="Since"/>.</param>
    public static string IsOfOneSheet(string run) => $"{Scope(run)} LIKE N'{ModuleProfile.OneSheet}%'";

    /// <summary>
    /// SQL expression: the moment a partial run has recorded for this sheet (<see cref="SheetMoments"/>), <c>NULL</c> - none. Such a month may
    /// never count as full, for instance with an approved sheet, so the moment of the whole month does not move on with its runs.
    /// </summary>
    /// <param name="run">Alias of <c>calc.CalculationRun</c>, as in <see cref="Since"/>.</param>
    /// <param name="sheetDefId">Sheet as it is written in the statement.</param>
    public static string RecordedOfSheet(string run, string sheetDefId)
        => $"""
           (SELECT TRY_CONVERT(datetime2(3), sm.[value], 126)
              FROM OPENJSON(CASE WHEN ISJSON({run}.ModulesProfileJson) = 1 THEN JSON_QUERY({run}.ModulesProfileJson, '$.{SheetMoments.ProfileKey}') END) AS sm
             WHERE sm.[key] = CAST({sheetDefId} AS nvarchar(12)) AND sm.[type] = 1)
           """;

    /// <summary>
    /// SQL expression: every change up to this moment is in the numbers of the open sheets of the month (<see cref="NumbersSince.Whole"/>), <c>NULL</c> - the
    /// run has not recorded it: it was full, or from before the record. ⚠ Says nothing about an approved sheet, <see cref="Since"/> does.
    /// </summary>
    /// <remarks>⛔ Private: what counts without the record is said here, in <see cref="OpenSheetsSince"/> and <see cref="OpenSheetsSinceOrAssumed"/>.</remarks>
    /// <param name="run">Alias of <c>calc.CalculationRun</c>, as in <see cref="Since"/>.</param>
    private static string RecordedOfOpenSheets(string run)
        => $"TRY_CONVERT(datetime2(3), JSON_VALUE(CASE WHEN ISJSON({run}.ModulesProfileJson) = 1 THEN {run}.ModulesProfileJson END, "
           + $"'$.{NumbersSince.ProfileKey}.{NumbersSince.WholeKey}'), 126)";

    /// <summary>
    /// Strict, SQL: since when the numbers of the open sheets hold every change, also in what they read of each other. A run without the record says it as
    /// <see cref="Since"/>, <c>NULL</c> - not known. <see cref="HeldSince"/> is the same in memory.
    /// </summary>
    /// <param name="run">Alias of <c>calc.CalculationRun</c>, as in <see cref="Since"/>.</param>
    public static string OpenSheetsSince(string run) => $"COALESCE({RecordedOfOpenSheets(run)}, {Since(run)})";

    /// <summary>Lenient, SQL: as <see cref="OpenSheetsSince"/>, but a run without the record says it as <see cref="SinceOrAssumed"/>, so it always has a moment.</summary>
    /// <param name="run">Alias of <c>calc.CalculationRun</c>, as in <see cref="Since"/>.</param>
    public static string OpenSheetsSinceOrAssumed(string run) => $"COALESCE({RecordedOfOpenSheets(run)}, {SinceOrAssumed(run)})";

    /// <summary>SQL condition: after this run an open sheet may hold what another one held before it. Without the record only a run of one sheet says so.</summary>
    /// <param name="run">Alias of <c>calc.CalculationRun</c>, as in <see cref="Since"/>.</param>
    public static string LeavesOpenSheetsBehind(string run) => $"({IsOfOneSheet(run)} OR {RecordedOfOpenSheets(run)} < {run}.StartedAt)";

    /// <summary>SQL expression, <c>bit</c>: the run was asked for the document (1) or for one sheet (0); <c>NULL</c> - it recorded neither.</summary>
    /// <param name="run">Alias of <c>calc.CalculationRun</c>, as in <see cref="Since"/>.</param>
    public static string IsOfDocument(string run)
        => $"CASE WHEN {Scope(run)} = {WholeDocument} THEN CAST(1 AS bit) WHEN {IsOfOneSheet(run)} THEN CAST(0 AS bit) END";

    /// <summary>
    /// SQL expression: the start of the last run that calculated the formulas of the sheet (<see cref="NumbersSince.Of"/>), <c>NULL</c> - the run has not
    /// recorded it. Of the original only: a copy may have been approved when the original was not.
    /// </summary>
    /// <param name="run">Alias of <c>calc.CalculationRun</c>, as in <see cref="Since"/>.</param>
    /// <param name="sheetDefId">Sheet as it is written in the statement.</param>
    public static string RecordedOfFormulas(string run, string sheetDefId)
        => $"""
           (SELECT TOP (1) TRY_CONVERT(datetime2(3), ns.[value], 126)
              FROM OPENJSON(CASE WHEN ISJSON({run}.ModulesProfileJson) = 1
                                 THEN JSON_QUERY({run}.ModulesProfileJson, '$.{NumbersSince.ProfileKey}') END) AS ns
             WHERE ns.[key] IN (CAST({sheetDefId} AS nvarchar(12)), N'{NumbersSince.DocumentKey}') AND ns.[value] IS NOT NULL
             ORDER BY CASE WHEN ns.[key] = N'{NumbersSince.DocumentKey}' THEN 1 ELSE 0 END)
           """;

    /// <summary>
    /// SQL condition: an approved sheet that the first run of the month left out is not behind the change (<see cref="NumbersSince.First"/>): it was approved after it,
    /// or had no number made before it. Only of a change up to that run, and of an approval from before it.
    /// </summary>
    /// <param name="run">Alias of <c>calc.CalculationRun</c>, as in <see cref="Since"/>.</param>
    /// <param name="approval">Alias of <c>wf.ApprovalState</c> of the sheet.</param>
    /// <param name="at">Moment of the change as it is written in the statement.</param>
    /// <remarks>
    /// F423: the moment is read as one value, and the list is opened only when the moment does not decide. As a table with both, it was opened for each
    /// table and registry of a document, also when the run had no such record.
    /// </remarks>
    public static string NotLeftBehindByFirst(string run, string approval, string at)
        => $"""
           EXISTS (SELECT 1
                     FROM (SELECT TRY_CONVERT(datetime2(3), JSON_VALUE(CASE WHEN ISJSON({run}.ModulesProfileJson) = 1 THEN {run}.ModulesProfileJson END,
                                                                       '$.{NumbersSince.ProfileKey}.{NumbersSince.FirstKey}.{NumbersSince.FirstAtKey}'), 126) AS StartedAt) AS fr
                    WHERE {approval}.ApprovedAt < fr.StartedAt AND {at} <= fr.StartedAt
                      AND ({at} <= {approval}.ApprovedAt
                           OR NOT EXISTS (SELECT 1
                                            FROM OPENJSON(CASE WHEN ISJSON({run}.ModulesProfileJson) = 1
                                                               THEN JSON_QUERY({run}.ModulesProfileJson, '$.{NumbersSince.ProfileKey}.{NumbersSince.FirstKey}.{NumbersSince.FirstHeldKey}') END) AS fh
                                           WHERE CAST(fh.[value] AS bigint) = {approval}.Id)))
           """;

    /// <summary>
    /// SQL condition: the change is named only because a number was kept for an approved later month (<see cref="NumbersSince.BeforeKept"/>). Without that
    /// number the run vouches for every sheet of the month up to it.
    /// </summary>
    /// <param name="run">Alias of <c>calc.CalculationRun</c>, as in <see cref="Since"/>.</param>
    /// <param name="at">Moment of the change as it is written in the statement.</param>
    public static string OnlyForKept(string run, string at)
        => $"{at} <= TRY_CONVERT(datetime2(3), JSON_VALUE(CASE WHEN ISJSON({run}.ModulesProfileJson) = 1 THEN {run}.ModulesProfileJson END, "
           + $"'$.{NumbersSince.ProfileKey}.{NumbersSince.BeforeKeptKey}'), 126)";

    /// <summary>
    /// SQL expression: when the sheet was calculated before a month of the approved sheet was approved (<see cref="NumbersBeforeApproval"/>), <c>NULL</c> -
    /// the run has not taken it over. A part of the record that is no object is left out, as <see cref="NumbersBeforeApproval.Read"/> does.
    /// </summary>
    /// <param name="run">Alias of <c>calc.CalculationRun</c>, as in <see cref="Since"/>.</param>
    /// <param name="approvedSheet">Sheet with the approved month as it is written in the statement.</param>
    /// <param name="sheetDefId">Sheet as it is written in the statement.</param>
    public static string RecordedBeforeApproval(string run, string approvedSheet, string sheetDefId)
        => $"""
           (SELECT TOP (1) TRY_CONVERT(datetime2(3), bn.[value], 126)
              FROM OPENJSON(CASE WHEN ISJSON({run}.ModulesProfileJson) = 1
                                 THEN JSON_QUERY({run}.ModulesProfileJson, '$.{NumbersBeforeApproval.ProfileKey}') END) AS bg
             CROSS APPLY OPENJSON(CASE WHEN bg.[type] = 5 THEN bg.[value] END, '$.{NumbersBeforeApproval.SheetsKey}') AS bs
             CROSS APPLY OPENJSON(CASE WHEN bg.[type] = 5 THEN bg.[value] END, '$.{NumbersBeforeApproval.NumbersKey}') AS bn
             WHERE bs.[value] = CAST({approvedSheet} AS nvarchar(12))
               AND bn.[key] IN (CAST({sheetDefId} AS nvarchar(12)), N'{NumbersSince.DocumentKey}')
             ORDER BY CASE WHEN bn.[key] = N'{NumbersSince.DocumentKey}' THEN 1 ELSE 0 END)
           """;

    /// <summary>SQL condition: the run is known to have calculated everything. ⚠ Not met by a run from before the column.</summary>
    /// <param name="run">As in <see cref="Since"/>.</param>
    public static string IsKnownFull(string run) => $"{run}.FullAsOfUtc = {run}.StartedAt";

    /// <summary>
    /// Strict, in memory: this very run calculated the whole month and took nothing over from an older one; unknown is <c>false</c>. A number it kept for an
    /// approved month (<see cref="NumbersSince.Kept"/>) is no reason to calculate again: the next run would keep it too.
    /// </summary>
    /// <param name="startedAt">Start of the run.</param>
    /// <param name="fullAsOf">Since when it vouches for the month, as stored.</param>
    /// <param name="profileJson">Its profile.</param>
    public static bool ByItself(DateTime startedAt, DateTime? fullAsOf, string? profileJson)
        => ModuleProfile.ReadInputsScope(profileJson) == ModuleProfile.DocumentInputsScope
           && (fullAsOf == startedAt || NumbersSince.Read(profileJson)?.Kept == true);

    /// <summary>
    /// In memory: this run calculated every open sheet of the month, or what it recorded says the others held every change up to it. ⚠ Says nothing
    /// about a sheet approved in the month: a run of the document leaves it out.
    /// </summary>
    /// <param name="startedAt">Start of the run.</param>
    /// <param name="fullAsOf">Since when it vouches for the month, as stored.</param>
    /// <param name="profileJson">Its profile.</param>
    public static bool HoldsOpenSheets(DateTime startedAt, DateTime? fullAsOf, string? profileJson)
        => ModuleProfile.ReadInputsScope(profileJson) == ModuleProfile.DocumentInputsScope
           || HeldSince(fullAsOf, profileJson, sheetDefId: null) >= startedAt;

    /// <summary>
    /// In memory: since when the numbers hold every change after a run that calculated only a part of the month - those of the open sheets
    /// (<see cref="OpenSheetsSince"/>) or of one sheet (<see cref="RecordedOfFormulas"/>). Without the record since the last full run,
    /// <c>null</c> - not known.
    /// </summary>
    /// <param name="fullAsOf">Since when it vouches for the month, as stored.</param>
    /// <param name="profileJson">Its profile.</param>
    /// <param name="sheetDefId">The sheet; <c>null</c> - the open sheets together.</param>
    public static DateTime? HeldSince(DateTime? fullAsOf, string? profileJson, int? sheetDefId)
    {
        var recorded = NumbersSince.Read(profileJson);
        return (sheetDefId is { } sheet ? recorded?.Of(sheet) : recorded?.Whole) ?? fullAsOf;
    }

    /// <summary>
    /// SQL expression: a profile with only the scope and the record of the numbers, <c>NULL</c> - none. A source that has it as <c>ModulesProfileJson</c> says
    /// the same as the run in <see cref="SinceOfSheet"/>, <see cref="OpenSheetsSinceOrAssumed"/> and <see cref="RecordedOfFormulas"/>, without the whole profile.
    /// </summary>
    /// <param name="run">Alias of <c>calc.CalculationRun</c>, as in <see cref="Since"/>.</param>
    public static string ShortProfile(string run) => $"""
        CASE WHEN ISJSON({run}.ModulesProfileJson) = 1
             THEN CONCAT(NCHAR(123), N'"inputsScope":"', STRING_ESCAPE(JSON_VALUE({run}.ModulesProfileJson, '$.inputsScope'), 'json'),
                         N'","{NumbersSince.ProfileKey}":', COALESCE(JSON_QUERY({run}.ModulesProfileJson, '$.{NumbersSince.ProfileKey}'), N'null'), NCHAR(125)) END
        """;

    private const string WholeDocument = $"N'{ModuleProfile.DocumentInputsScope}'";

    private static string Scope(string run)
        => $"CASE WHEN ISJSON({run}.ModulesProfileJson) = 1 THEN JSON_VALUE({run}.ModulesProfileJson, '$.inputsScope') END";

    /// <summary>
    /// Lenient, SQL: <c>FullAsOfUtc</c>, then <c>InputsAsOfUtc</c> (the run carried older results over), then the start of the run.
    /// </summary>
    /// <param name="run">As in <see cref="Since"/>.</param>
    public static string SinceOrAssumed(string run) => $"COALESCE({run}.FullAsOfUtc, {run}.InputsAsOfUtc, {run}.StartedAt)";

    /// <summary>
    /// Current runs with the moment of <see cref="SinceOrAssumed"/>, to be joined into a LINQ query. The same SQL text, so the two
    /// cannot differ.
    /// </summary>
    /// <remarks>
    /// ⛔ To be joined by the project, the month and the document (or <c>DocumentId IS NULL</c>, the run of a whole project), each by an equality:
    /// a seek for each month. The status is text, not a parameter, because the index holds the current runs only. Text alone is not enough: with old
    /// statistics the server read all runs once for each month (75,510 pages for 600 months; with the seek 7,600, whatever the statistics say).
    /// </remarks>
    /// <param name="db">Context.</param>
    public static IQueryable<RunMoment> Moments(EcrDbContext db)
        => db.Database.SqlQuery<RunMoment>(FormattableStringFactory.Create(
            $$"""
            SELECT r.Id AS Id, r.ProjectId AS ProjectId, r.DocumentId AS DocumentId, r.PeriodKey AS PeriodKey,
                   {{SinceOrAssumed("r")}} AS Since, r.StartedAt AS StartedAt
              FROM calc.CalculationRun AS r WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
             WHERE r.Status = N'{{CalculationRun.CurrentStatus}}'
            """));

    /// <summary>
    /// What the runs have recorded of the sheets, one line for a run, to be read by the ids of the runs and judged in memory (<see cref="RunRecord.Calculated"/>).
    /// ⛔ Never joined to the tables of the months: the profile of a run is up to tens of KB, and it was parsed again for each table that reads the registry.
    /// </summary>
    /// <param name="db">Context.</param>
    public static IQueryable<RunRecord> Records(EcrDbContext db)
        => db.Database.SqlQuery<RunRecord>(FormattableStringFactory.Create(
            $$"""
            SELECT r.Id AS RunId, {{Scope("r")}} AS Scope,
                   CASE WHEN ISJSON(r.ModulesProfileJson) = 1 THEN JSON_QUERY(r.ModulesProfileJson, '$.{{NumbersSince.ProfileKey}}') END AS Numbers,
                   CAST(CASE WHEN {{IsOfOneSheet("r")}}
                                  AND EXISTS (SELECT 1 FROM aud.RowChange AS m WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey, ChangedAt)))
                                               WHERE m.DocumentId = r.DocumentId AND m.PeriodKey = r.PeriodKey AND m.ChangedAt >= r.StartedAt
                                                 AND m.Origin = N'{{CellChangeOrigins.FormulasNotWorkedOut}}') THEN 1 ELSE 0 END AS bit) AS ReaderIsBehind
              FROM calc.CalculationRun AS r
            """));

    /// <summary>What a run has recorded of the sheets it calculated.</summary>
    internal sealed class RunRecord
    {
        /// <summary><see cref="Numbers"/>, parsed once for all sheets.</summary>
        private NumbersSince? _parsed;

        public long RunId { get; init; }

        /// <summary>What the run calculated: the whole document, <see cref="ModuleProfile.OneSheet"/> and the id of a sheet, or not recorded.</summary>
        public string? Scope { get; init; }

        /// <summary>The value of <see cref="NumbersSince.ProfileKey"/>; <c>null</c> - not recorded.</summary>
        public string? Numbers { get; init; }

        /// <summary>
        /// The run calculated one sheet, and a sheet of the month that reads it holds the numbers of before (<c>ReaderMonthMarks</c>): the month has to be
        /// calculated, whichever sheet reads the registry itself. Any later run of the month ends it, as it ends the mark.
        /// </summary>
        public bool ReaderIsBehind { get; init; }

        /// <summary>
        /// Whether the formulas of the sheet were calculated since a change that is older than the run, and no reader is behind.
        /// The record says it of the original, and it knows
        /// that of an approved one only the copies were calculated. Of a copy, and of a run without the record, only the scope is known.
        /// </summary>
        /// <param name="sheetDefId">Sheet.</param>
        /// <param name="copy">The numbers are those of a copy of the sheet.</param>
        /// <param name="changedAt">Moment of the change.</param>
        public bool Calculated(int sheetDefId, bool copy, DateTime? changedAt)
            => !ReaderIsBehind
               && (!copy && Numbers is not null && (_parsed ??= NumbersSince.ReadEntries(Numbers)) is { } numbers
                   ? numbers.Of(sheetDefId) >= changedAt
                   : string.Equals(Scope, ModuleProfile.OneSheet + sheetDefId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));
    }

    /// <summary>A current run and since when its month counts as calculated.</summary>
    internal sealed class RunMoment
    {
        public long Id { get; init; }

        public int? ProjectId { get; init; }

        public long? DocumentId { get; init; }

        public int? PeriodKey { get; init; }

        public DateTime Since { get; init; }

        public DateTime StartedAt { get; init; }
    }
}
