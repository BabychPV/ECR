// src/Ecr.Infrastructure/Jobs/DataIntegrityInvariantChecks.cs
using System.Diagnostics;
using System.Text.RegularExpressions;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Data integrity invariants of calculated data (integ-data-integrity-invariants; human 20.12: the numbers either equal what
/// was calculated from the current inputs, or are visibly stale, or do not exist; no duplicates) - part of
/// <see cref="ConsistencyCheckJob"/>.
/// </summary>
/// <remarks>
/// <para>
/// One set-based SELECT per rule, from the embedded file <c>Persistence/Sql/integrity/data-integrity-invariants.sql</c>; the
/// read-only tool <c>tools/check-data-integrity.ps1</c> runs the same file, so the nightly check and the DBA check can not drift.
/// The number of SQL commands of a pass equals the number of rules - it does not grow with documents, rows or users.
/// </para>
/// <para>
/// ⚠ "Current" is the run status (<c>calc.CalculationRun.Status = 'Current'</c>), and "effective" is the reader rule
/// (<see cref="CurrentRunSelection.Effective"/>): a project run counts for a document only while that document has no own Current
/// run of the period. A different rule here would report what no reader shows, or miss what every reader shows.
/// </para>
/// </remarks>
/// <param name="db">Context of the job.</param>
/// <param name="utcNow">Moment of the pass (UTC).</param>
internal sealed partial class DataIntegrityInvariantChecks(EcrDbContext db, DateTime utcNow)
{
    /// <summary>A: two effective current results for one natural key (document or subject, period, row, methodology, output).</summary>
    public const string DuplicateCurrentResultRule = "CALC_DUPLICATE_CURRENT_RESULT";

    /// <summary>B: a Current run that did not finish successfully.</summary>
    public const string CurrentRunNotSucceededRule = "CALC_CURRENT_RUN_NOT_SUCCEEDED";

    /// <summary>B': rows added/deleted after the effective run started, older than the grace, and the stale marker does not show it.</summary>
    public const string UnmarkedInputChangeRule = "CALC_UNMARKED_INPUT_CHANGE";

    /// <summary>C: one document period shows results of two runs, or a run's results sit in another period.</summary>
    public const string PeriodMixedRunsRule = "CALC_PERIOD_MIXED_RUNS";

    /// <summary>D: an effective current result of a deleted document, table instance or row.</summary>
    public const string OrphanCurrentResultRule = "CALC_ORPHAN_CURRENT_RESULT";

    /// <summary>E: one source event stored twice under different row keys.</summary>
    public const string DuplicateSourceRowRule = "CALC_DUPLICATE_SOURCE_ROW";

    /// <summary>F: numbers of a subject month are older than its last failed (not refused) run.</summary>
    public const string SubjectFailedAfterCurrentRule = "CALC_SUBJECT_FAILED_AFTER_CURRENT";

    /// <summary>G: a write into an approved month made after the approval, whatever made it.</summary>
    public const string ApprovedMonthChangedRule = "APPROVED_MONTH_CHANGED";

    /// <summary>H: a published permit type without a field of a role the application reads (integ-permit-field-roles).</summary>
    public const string PermitFieldRoleMissingRule = "PERMIT_FIELD_ROLE_MISSING";

    /// <summary>Input changes younger than this are still being recalculated (the queue delays and coalesces recalculation).</summary>
    public static readonly TimeSpan InputGrace = TimeSpan.FromMinutes(30);

    /// <summary>Resource name of the SQL file (see the project file).</summary>
    public const string ResourceName = "EcrIntegrity/data-integrity-invariants.sql";

    /// <summary>Rules in pass order.</summary>
    public static IReadOnlyList<string> Rules { get; } =
    [
        DuplicateCurrentResultRule,
        CurrentRunNotSucceededRule,
        UnmarkedInputChangeRule,
        PeriodMixedRunsRule,
        OrphanCurrentResultRule,
        DuplicateSourceRowRule,
        SubjectFailedAfterCurrentRule,
        ApprovedMonthChangedRule,
        PermitFieldRoleMissingRule,
    ];

    private static readonly Lazy<IReadOnlyDictionary<string, string>> Sections = new(LoadSections);

    /// <summary>Finding entity of a rule (one per rule; D-480 replaces the findings of exactly this area).</summary>
    /// <param name="ruleCode">Rule code.</param>
    public static string EntityTypeOf(string ruleCode) => ruleCode switch
    {
        DuplicateCurrentResultRule or PeriodMixedRunsRule or OrphanCurrentResultRule => CalculationConsistencyChecks.ResultEntity,
        CurrentRunNotSucceededRule => CalculationConsistencyChecks.RunEntity,
        UnmarkedInputChangeRule => "aud.RowChange",
        DuplicateSourceRowRule or SubjectFailedAfterCurrentRule => "calc.CalcSubject",
        ApprovedMonthChangedRule => StaleApprovedDependentCheck.EntityType,
        PermitFieldRoleMissingRule => "cfg.PermitTypeDef",
        _ => throw new ArgumentOutOfRangeException(nameof(ruleCode), ruleCode, "Unknown integrity rule."),
    };

    /// <summary>SQL text of one rule (for tests and the tool).</summary>
    /// <param name="ruleCode">Rule code.</param>
    public static string SqlOf(string ruleCode) => Sections.Value[ruleCode];

    /// <summary>All rules, one command each; each with its own time.</summary>
    /// <param name="limit">Findings per rule.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="projectId">Only this project (document rules); subject rules are skipped.</param>
    /// <param name="calcSubjectId">Only this subject (subject rules); document rules are skipped.</param>
    public async Task<IReadOnlyList<CalcCheckOutcome>> RunAllAsync(
        int limit, CancellationToken ct, int? projectId = null, int? calcSubjectId = null)
    {
        var outcomes = new List<CalcCheckOutcome>(Rules.Count);
        foreach (var rule in Rules)
        {
            var watch = Stopwatch.StartNew();
            var rows = await RunAsync(rule, limit, projectId, calcSubjectId, ct).ConfigureAwait(false);
            var findings = rows.Take(limit).Select(r => ToFinding(rule, r)).ToList();
            outcomes.Add(new CalcCheckOutcome(rule, findings, rows.Count <= limit, watch.ElapsedMilliseconds));
        }

        return outcomes;
    }

    /// <summary>Raw rows of one rule (at most <paramref name="limit"/> + 1).</summary>
    /// <param name="rule">Rule code.</param>
    /// <param name="limit">Findings per rule.</param>
    /// <param name="projectId">Project scope.</param>
    /// <param name="calcSubjectId">Subject scope.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<List<IntegrityRow>> RunAsync(
        string rule, int limit, int? projectId, int? calcSubjectId, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        var parameters = new object[]
        {
            new SqlParameter("@ProjectId", System.Data.SqlDbType.Int) { Value = (object?)projectId ?? DBNull.Value },
            new SqlParameter("@CalcSubjectId", System.Data.SqlDbType.Int) { Value = (object?)calcSubjectId ?? DBNull.Value },
            new SqlParameter("@GraceBefore", System.Data.SqlDbType.DateTime2) { Value = utcNow - InputGrace },
            new SqlParameter("@Limit", System.Data.SqlDbType.Int) { Value = limit },
        };

        return await db.Database
            .SqlQueryRaw<IntegrityRow>(SqlOf(rule), parameters)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    private static CalcFinding ToFinding(string rule, IntegrityRow row)
    {
        var severity = rule is UnmarkedInputChangeRule or DuplicateSourceRowRule or SubjectFailedAfterCurrentRule
            or PermitFieldRoleMissingRule ? (byte)2 : (byte)3;
        var text = rule switch
        {
            DuplicateSourceRowRule =>
                ConsistencyCheckJob.FindingText(rule, ("subjectId", row.EntityId), ("count", row.Cnt), ("detail", row.Info ?? "-")),
            SubjectFailedAfterCurrentRule => ConsistencyCheckJob.FindingText(
                rule, ("subjectId", row.EntityId), ("period", (object?)row.PeriodKey ?? "-"), ("runId", (object?)row.RunId ?? "-"),
                ("detail", row.Info ?? "-")),
            // Info: "<type code>: <role>, <role>" (a code holds no colon).
            PermitFieldRoleMissingRule => ConsistencyCheckJob.FindingText(
                rule, ("typeCode", (row.Info ?? "-").Split(": ")[0]), ("roles", (row.Info ?? "-").Split(": ")[^1])),
            _ => ConsistencyCheckJob.FindingText(
                rule,
                ("documentId", (object?)row.DocumentId ?? "-"),
                ("period", (object?)row.PeriodKey ?? "-"),
                ("runId", (object?)row.RunId ?? "-"),
                ("count", row.Cnt),
                ("detail", row.Info ?? "-")),
        };
        return new CalcFinding(rule, severity, EntityTypeOf(rule), row.EntityId, text, row.PeriodKey);
    }

    private static IReadOnlyDictionary<string, string> LoadSections()
    {
        using var stream = typeof(DataIntegrityInvariantChecks).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource {ResourceName} is missing.");
        using var reader = new StreamReader(stream);
        return Split(reader.ReadToEnd());
    }

    /// <summary>Sections "-- @rule CODE" of the file text.</summary>
    /// <param name="text">File text.</param>
    public static IReadOnlyDictionary<string, string> Split(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var parts = RuleMarker().Split(text);
        var sections = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i + 1 < parts.Length; i += 2)
        {
            sections[parts[i]] = parts[i + 1].Trim();
        }

        return sections;
    }

    [GeneratedRegex(@"^-- @rule ([A-Z_]+)\s*$", RegexOptions.Multiline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex RuleMarker();
}

/// <summary>Row of an integrity rule (column contract of the SQL file).</summary>
/// <param name="EntityId">Finding entity.</param>
/// <param name="PeriodKey">Period, if any.</param>
/// <param name="DocumentId">Document, if any.</param>
/// <param name="RunId">Run, if any.</param>
/// <param name="Info">Short detail (key, reason).</param>
/// <param name="Cnt">How many rows/runs the finding covers.</param>
internal sealed record IntegrityRow(long EntityId, int? PeriodKey, long? DocumentId, long? RunId, string? Info, int Cnt);
