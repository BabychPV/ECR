// src/Ecr.Infrastructure/Persistence/GasCompositionStore.cs
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Errors;
using Ecr.Application.GasComposition;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Flert;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="IGasCompositionStore"/> над довідниками складу газу (D-610).</summary>
/// <param name="db">Контекст.</param>
/// <param name="policy">How long to wait for the lock of a sheet; <c>null</c> - as <see cref="SheetEditGatePolicy.Default"/>.</param>
/// <remarks>
/// ⚠ Читає довідники напряму (поля за кодом), а не через загальний перелік записів: сторінці потрібні три рівні разом
/// (потік → версії → рядки складу), і пакетне читання тут — три запити на всю базу (523 потоки, ~1 000 версій).
/// </remarks>
public sealed class GasCompositionStore(EcrDbContext db, SheetEditGatePolicy? policy = null) : IGasCompositionStore
{
    /// <summary>The registries are found by their system role (data), not by a code written here.</summary>
    private static readonly string[] Roles =
    [
        FlertCompositionSchema.StreamRole, FlertCompositionSchema.CaseRole,
        FlertCompositionSchema.CompositionRole, FlertCompositionSchema.ComponentRole,
    ];

    /// <inheritdoc />
    public async Task<GasRegistryIds?> FindRegistriesAsync(CancellationToken ct)
    {
        var roles = Roles;
        var found = await db.RegistryDefs.AsNoTracking()
            .Where(d => d.SystemRole != null && roles.Contains(d.SystemRole))
            .Select(d => new { d.SystemRole, d.Id })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var byRole = found.ToDictionary(d => d.SystemRole!, d => d.Id, StringComparer.Ordinal);

        return roles.All(byRole.ContainsKey)
            ? new GasRegistryIds(
                byRole[FlertCompositionSchema.StreamRole],
                byRole[FlertCompositionSchema.CaseRole],
                byRole[FlertCompositionSchema.CompositionRole],
                byRole[FlertCompositionSchema.ComponentRole])
            : null;
    }

    /// <inheritdoc />
    public async Task<GasRegistriesWithSumCheck?> FindRegistriesWithSumCheckAsync(CancellationToken ct)
    {
        var roles = Roles;

        // One command: a registry without a rule gives one row, one with several rules a row for each (there are a handful).
        var found = await (
                from d in db.RegistryDefs.AsNoTracking()
                where d.SystemRole != null && roles.Contains(d.SystemRole)
                join r in db.RegistryRuleDefs.AsNoTracking()
                        .Where(r => r.IsActive && r.RuleKind == RegistryRuleKind.Expression && r.ParametersJson != null)
                    on d.Id equals r.RegistryDefId into ruleRows
                from rule in ruleRows.DefaultIfEmpty()
                select new
                {
                    d.SystemRole,
                    d.Id,
                    d.Code,
                    RuleCode = rule == null ? null : rule.Code,
                    ParametersJson = rule == null ? null : rule.ParametersJson,
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var byRole = found.ToLookup(d => d.SystemRole!, StringComparer.Ordinal);
        if (!roles.All(byRole.Contains))
        {
            return null;
        }

        var cases = byRole[FlertCompositionSchema.CaseRole].ToList();
        var composition = byRole[FlertCompositionSchema.CompositionRole].First();
        return new GasRegistriesWithSumCheck(
            new GasRegistryIds(
                byRole[FlertCompositionSchema.StreamRole].First().Id,
                cases[0].Id,
                composition.Id,
                byRole[FlertCompositionSchema.ComponentRole].First().Id),
            GasCompositionRules.SumCheckOf(
                cases[0].Code,
                composition.Code,
                cases.Where(c => c.RuleCode != null).Select(c => ((string Code, string? ParametersJson))(c.RuleCode!, c.ParametersJson))),
            composition.Code);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GasCaseName>> ListCaseNamesAsync(IReadOnlyCollection<long> caseEntryIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caseEntryIds);
        var ids = caseEntryIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        var found = await (
                from e in db.RegistryEntries.AsNoTracking()
                where ids.Contains(e.Id)
                join d in db.RegistryDefs.AsNoTracking() on e.RegistryDefId equals d.Id
                where d.SystemRole == FlertCompositionSchema.CaseRole
                select new
                {
                    e.Id,
                    e.Code,
                    e.ValidFrom,
                    Name = (from v in db.RegistryValues
                            join f in db.RegistryFieldDefs on v.RegistryFieldDefId equals f.Id
                            where v.RegistryEntryId == e.Id && f.Code == FlertCompositionSchema.CaseName
                            select v.ValueString).FirstOrDefault(),
                    Stream = (from link in db.RegistryValues
                              join f in db.RegistryFieldDefs on link.RegistryFieldDefId equals f.Id
                              where link.RegistryEntryId == e.Id && f.Code == FlertCompositionSchema.CaseStream
                              join v in db.RegistryValues on link.ValueRefEntryId equals (long?)v.RegistryEntryId
                              join of in db.RegistryFieldDefs on v.RegistryFieldDefId equals of.Id
                              where of.Code == FlertCompositionSchema.StreamName
                              select v.ValueString).FirstOrDefault(),
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. found.Select(e => new GasCaseName(
            e.Id, string.IsNullOrWhiteSpace(e.Stream) ? null : e.Stream, string.IsNullOrWhiteSpace(e.Name) ? e.Code : e.Name, e.ValidFrom))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GasStreamRecord>> ListStreamsAsync(GasRegistryIds ids, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var fields = await FieldsAsync(ids.Stream, ct).ConfigureAwait(false);
        var entries = await db.RegistryEntries.AsNoTracking()
            .Where(e => e.RegistryDefId == ids.Stream && !e.IsDeleted)
            .Select(e => e.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var values = await ValuesAsync(ids.Stream, ct).ConfigureAwait(false);

        return [.. entries.Select(id =>
        {
            var v = new Row(values, fields, id);
            return new GasStreamRecord(
                id,
                (int)(v.Number(FlertCompositionSchema.StreamLegacyId) ?? 0),
                v.Text(FlertCompositionSchema.StreamNumber),
                v.Text(FlertCompositionSchema.StreamName),
                v.Bool(FlertCompositionSchema.StreamIsOnshore) ?? false,
                v.Bool(FlertCompositionSchema.StreamIsSour) ?? false,
                v.Bool(FlertCompositionSchema.StreamIsHmb) ?? false,
                v.Text(FlertCompositionSchema.StreamHmbDoc),
                v.Number(FlertCompositionSchema.StreamGroup) is { } g ? (int)g : null,
                v.Bool(FlertCompositionSchema.StreamExcludeInList) ?? false);
        })];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GasVersionRecord>> ListVersionsAsync(GasRegistryIds ids, long? streamEntryId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var caseFields = await FieldsAsync(ids.Case, ct).ConfigureAwait(false);
        var rowFields = await FieldsAsync(ids.Composition, ct).ConfigureAwait(false);
        var streamField = caseFields.GetValueOrDefault(FlertCompositionSchema.CaseStream);

        var cases = db.RegistryEntries.AsNoTracking().Where(e => e.RegistryDefId == ids.Case && !e.IsDeleted);
        if (streamEntryId is { } streamId)
        {
            cases = cases.Where(e => db.RegistryValues.Any(v =>
                v.RegistryEntryId == e.Id && v.RegistryFieldDefId == streamField && v.ValueRefEntryId == streamId));
        }

        var entries = await cases
            .Select(e => new { e.Id, e.Code, e.ValidFrom, e.ValidTo })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var caseIds = entries.Select(e => e.Id).ToList();

        var caseValues = await (
                from v in db.RegistryValues.AsNoTracking()
                join e in cases on v.RegistryEntryId equals e.Id
                where e.RegistryDefId == ids.Case
                select v)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var caseLookup = caseValues.ToLookup(v => v.RegistryEntryId);

        var caseField = rowFields.GetValueOrDefault(FlertCompositionSchema.RowCase);
        var componentField = rowFields.GetValueOrDefault(FlertCompositionSchema.RowComponent);
        var molField = rowFields.GetValueOrDefault(FlertCompositionSchema.RowMolPct);
        var rows = await (
                from row in db.RegistryEntries.AsNoTracking()
                where row.RegistryDefId == ids.Composition && !row.IsDeleted
                join caseValue in db.RegistryValues.AsNoTracking() on row.Id equals caseValue.RegistryEntryId
                where caseValue.RegistryFieldDefId == caseField
                join parent in cases on caseValue.ValueRefEntryId equals parent.Id
                join componentValue in db.RegistryValues.AsNoTracking() on row.Id equals componentValue.RegistryEntryId
                where componentValue.RegistryFieldDefId == componentField
                join component in db.RegistryEntries.AsNoTracking() on componentValue.ValueRefEntryId equals component.Id
                join molValue in db.RegistryValues.AsNoTracking() on row.Id equals molValue.RegistryEntryId
                where molValue.RegistryFieldDefId == molField
                select new
                {
                    CaseId = parent.Id,
                    row.Id,
                    row.Code,
                    Component = component.Code,
                    MolPct = molValue.ValueNumeric ?? 0m,
                    row.IsActive,
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var rowLookup = rows.ToLookup(r => r.CaseId);

        return [.. entries.Select(e =>
        {
            var v = new Row(caseLookup[e.Id], caseFields);
            return new GasVersionRecord(
                e.Id,
                e.Code,
                (long)(v.Ref(FlertCompositionSchema.CaseStream) ?? 0),
                v.Text(FlertCompositionSchema.CaseName) ?? e.Code,
                e.ValidFrom,
                e.ValidTo,
                v.Number(FlertCompositionSchema.CaseTemperature),
                v.Number(FlertCompositionSchema.CaseDensityOp),
                v.Number(FlertCompositionSchema.CaseMwHysys),
                v.Number(FlertCompositionSchema.CaseZ),
                v.Text(FlertCompositionSchema.CaseRuleParse),
                v.Number(FlertCompositionSchema.CaseLegacyTypeId) is { } t ? (int)t : null,
                v.Number(FlertCompositionSchema.CaseLegacyCompositionId) is { } c ? (int)c : null,
                v.Text(FlertCompositionSchema.CaseFlertAliases),
                [.. rowLookup[e.Id].Select(r => new GasRowRecord(r.Id, r.Code, r.Component, r.MolPct, r.IsActive))]);
        })];
    }

    /// <inheritdoc />
    public async Task<GasStreamMarks> ReadMarksAsync(GasRegistryIds ids, long streamEntryId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        const string ofStream = FlertCompositionSchema.CaseStream;
        const string ofCase = FlertCompositionSchema.RowCase;
        var rows = await db.Database.SqlQuery<MarkRow>($"""
            WITH cases AS (
                SELECT e.Id
                  FROM cfg.RegistryFieldDef AS f
                  JOIN dic.RegistryValue AS v ON v.RegistryFieldDefId = f.Id AND v.ValueRefEntryId = {streamEntryId}
                  JOIN dic.RegistryEntry AS e ON e.Id = v.RegistryEntryId AND e.RegistryDefId = {ids.Case} AND e.IsDeleted = 0
                 WHERE f.RegistryDefId = {ids.Case} AND f.Code = {ofStream}),
            owned AS (
                SELECT CAST(0 AS bigint) AS Owner, e.Id
                  FROM dic.RegistryEntry AS e
                 WHERE e.Id = {streamEntryId} AND e.RegistryDefId = {ids.Stream} AND e.IsDeleted = 0
                UNION ALL
                SELECT c.Id, c.Id FROM cases AS c
                UNION ALL
                SELECT c.Id, r.Id
                  FROM cases AS c
                  JOIN dic.RegistryValue AS v ON v.ValueRefEntryId = c.Id
                  JOIN cfg.RegistryFieldDef AS f ON f.Id = v.RegistryFieldDefId AND f.RegistryDefId = {ids.Composition} AND f.Code = {ofCase}
                  JOIN dic.RegistryEntry AS r ON r.Id = v.RegistryEntryId AND r.RegistryDefId = {ids.Composition} AND r.IsDeleted = 0)
            SELECT x.Owner, COUNT_BIG(*) AS Items, MAX(x.Number) AS Last
              FROM (SELECT o.Owner, ISNULL(CAST(e.RowVer AS bigint), 0) AS Number FROM owned AS o JOIN dic.RegistryEntry AS e ON e.Id = o.Id
                    UNION ALL
                    SELECT o.Owner, ISNULL(CAST(v.RowVer AS bigint), 0) FROM owned AS o JOIN dic.RegistryValue AS v ON v.RegistryEntryId = o.Id) AS x
             GROUP BY x.Owner
            """).ToListAsync(ct).ConfigureAwait(false);
        var marks = rows.ToDictionary(r => r.Owner, r => new GasMark(r.Items, r.Last));
        marks.Remove(0, out var stream);
        return new GasStreamMarks(stream, marks);
    }

    /// <summary>State of the stream (<c>Owner</c> 0) or of a version.</summary>
    private sealed record MarkRow(long Owner, long Items, long Last);

    /// <inheritdoc />
    public async Task<long?> FindStreamOfVersionAsync(GasRegistryIds ids, long versionId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        return await (
                from e in db.RegistryEntries.AsNoTracking()
                where e.Id == versionId && e.RegistryDefId == ids.Case && !e.IsDeleted
                join v in db.RegistryValues.AsNoTracking() on e.Id equals v.RegistryEntryId
                join f in db.RegistryFieldDefs.AsNoTracking() on v.RegistryFieldDefId equals f.Id
                where f.Code == FlertCompositionSchema.CaseStream
                select v.ValueRefEntryId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Назва компонента за мовами — лише справжня: імпорт заводить запис із назвою, рівною коду FLERT (<c>MMercaptan</c>), і
    /// така «назва» нічого не каже; її відкидаємо, щоб клієнт показав типову з каталогу рядків.
    /// </summary>
    public static IReadOnlyDictionary<string, string> NamesOf(string code, LocalizedText? display)
        => (display?.Values ?? new Dictionary<string, string>())
            .Where(p => !string.IsNullOrWhiteSpace(p.Value) && !string.Equals(p.Value.Trim(), code, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(p => p.Key, p => p.Value.Trim(), StringComparer.Ordinal);

    /// <inheritdoc />
    public async Task<IReadOnlyList<GasComponentRecord>> ListComponentsAsync(GasRegistryIds ids, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var fields = await FieldsAsync(ids.Component, ct).ConfigureAwait(false);
        var entries = await db.RegistryEntries.AsNoTracking()
            .Where(e => e.RegistryDefId == ids.Component && !e.IsDeleted && e.IsActive)
            .Select(e => new { e.Id, e.Code, e.DisplayL10n, e.Ordinal })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var values = await ValuesAsync(ids.Component, ct).ConfigureAwait(false);

        return [.. entries.Select(e =>
        {
            var v = new Row(values, fields, e.Id);
            return new GasComponentRecord(e.Id, e.Code, NamesOf(e.Code, e.DisplayL10n), v.Text(FlertCompositionSchema.ComponentFormula),
                v.Number(FlertCompositionSchema.ComponentMolarMass), e.Ordinal,
                v.Text(FlertCompositionSchema.ComponentGroup));
        })];
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Той самий зв'язок «документ → довідник», що <see cref="RegistryImpactStore"/>: актуальний прогін методології, версія
    /// якої читає довідник (<c>cfg.RegistryUse</c>, <c>SourceKind = 1</c>). Замкнений — період <c>Closed</c> або аркуш
    /// оригіналу (<c>SheetCopyId = null</c>) у стані <c>Approved</c> того самого документа й періоду.
    /// </remarks>
    public Task<IReadOnlyList<GasLockedPeriod>> ListLockedPeriodsAsync(GasRegistryIds ids, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        return LockedPeriodsAsync([.. ids.All], ct);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<GasLockedPeriod>> ListLockedPeriodsAsync(IReadOnlyCollection<int> registryDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registryDefIds);
        return LockedPeriodsAsync([.. registryDefIds.Distinct()], ct);
    }

    /// <summary>
    /// Замкнені періоди за довідниками: їх читає методологія або формула шаблону. ✎ D4 (REVIEW-sg-flaring): вікно періоду — з <c>doc.Period.PeriodStart/PeriodEnd</c>,
    /// а не з арифметики ключа (квартальний і довільний ключі не <c>yyyyMM</c>/<c>yyyy00</c>).
    /// </summary>
    private async Task<IReadOnlyList<GasLockedPeriod>> LockedPeriodsAsync(List<int> registryIds, CancellationToken ct)
    {
        if (registryIds.Count == 0)
        {
            return [];
        }

        // Asked first: inside the statement below they would be looked up again for every document of every month.
        var versions = await ReadingVersionsAsync(registryIds, ct).ConfigureAwait(false);

        var readers = await RegistryImpactStore.FormulaReadersAsync(db, registryIds, ct).ConfigureAwait(false);
        var asked = Stopwatch.StartNew();

        // A formula of a template leaves no result of a run: its months are found by its tables, as in DependentsAsync. The approval is that of the
        // sheet with the formula, or of its copy, which has the formulas too: another approved sheet keeps its number whatever the list says.
        var byFormula =
            from read in readers
            join table in db.TableDefs.AsNoTracking() on read.TableDefId equals table.Id
            join document in db.Documents.AsNoTracking() on read.DocumentId equals document.Id
            join period in db.Periods.AsNoTracking()
                on new { document.ProjectId, read.PeriodKey } equals new { period.ProjectId, PeriodKey = period.PeriodKeyValue }
            select new
            {
                read.PeriodKey,
                period.PeriodStart,
                period.PeriodEnd,
                Closed = period.State == PeriodState.Closed,
                Approved = db.ApprovalStates.Any(s => s.DocumentId == read.DocumentId && s.PeriodKey == read.PeriodKey
                                                       && s.SheetDefId == table.SheetDefId && s.SheetCopyId == read.SheetCopyId
                                                       && s.Status == DocumentStatus.Approved),
            };

        var live = byFormula
            .Where(r => r.Closed || r.Approved)
            .Select(r => new { r.PeriodKey, r.PeriodStart, r.PeriodEnd, r.Closed })
            .Distinct();
        var rows = await live.ToListAsync(ct).ConfigureAwait(false);

        // After the live tables: a year that is moved to the archive between the two commands is in the second answer.
        var others = await OtherLocksAsync(registryIds, versions, asked.Elapsed, ct).ConfigureAwait(false);

        // H05: a year that came back from it meanwhile may be in neither. It is among the live ones now, so once more is enough.
        if (others.RemoveAll(r => r.PeriodKey == CameBack) > 0)
        {
            rows.AddRange(await live.ToListAsync(ct).ConfigureAwait(false));
            others.AddRange(await OtherLocksAsync(registryIds, versions, asked.Elapsed, ct).ConfigureAwait(false));
            others.RemoveAll(r => r.PeriodKey == CameBack);
        }

        return [.. rows
            .Select(r => (r.PeriodKey, r.PeriodStart, r.PeriodEnd, r.Closed))
            .Concat(others.Select(r => (r.PeriodKey, r.PeriodStart, r.PeriodEnd, r.Closed)))
            .GroupBy(r => (r.PeriodKey, r.PeriodStart, r.PeriodEnd))
            .Select(g => new GasLockedPeriod(
                g.Key.PeriodKey,
                g.Any(r => r.Closed) ? GasLockedPeriod.Closed : GasLockedPeriod.Approved,
                g.Key.PeriodStart,
                g.Key.PeriodEnd))
            .OrderBy(p => p.PeriodKey)
            .ThenBy(p => p.Start)];
    }

    /// <summary>Methodology versions that name one of the reference lists.</summary>
    private Task<List<int>> ReadingVersionsAsync(List<int> registryIds, CancellationToken ct)
        => db.RegistryUses.AsNoTracking().Named()
            .Where(use => use.SourceKind == RegistryUse.MethodologyVersionSource && registryIds.Contains(use.RegistryDefId))
            .Select(use => use.SourceId)
            .Distinct()
            .ToListAsync(ct);

    /// <summary>The name of the lock of a sheet in review.</summary>
    private static readonly string SubmittedSheet = SheetEditGate.ResourceSql("s.DocumentId", "s.SheetDefId", "s.PeriodKey", "s.SheetCopyId");

    /// <summary>What reads the lists, for <see cref="TakeSheets"/> and <see cref="EnterOpenMonths"/>.</summary>
    private const string EnterSheets = """
        SET NOCOUNT ON;
        DECLARE @until datetime2(3) = DATEADD(millisecond, @LockTimeout, SYSUTCDATETIME());
        DECLARE @read TABLE (Id int NOT NULL PRIMARY KEY);
        INSERT INTO @read (Id) SELECT DISTINCT CAST(j.[value] AS int) FROM OPENJSON(@Versions) AS j;
        DECLARE @formulaSheets TABLE (SheetDefId int NOT NULL PRIMARY KEY);
        INSERT INTO @formulaSheets (SheetDefId)
        SELECT DISTINCT t.SheetDefId
          FROM cfg.RegistryUse AS u
          JOIN cfg.FormulaDef AS f ON f.Id = u.SourceId AND f.IsDeleted = 0
          JOIN cfg.TableDef AS t ON t.Id = f.TableDefId
         WHERE u.SourceKind = @TemplateFormula
           AND u.RegistryDefId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON(@Registries) AS j);

        DECLARE @sheets TABLE (Ord int IDENTITY(1, 1) NOT NULL PRIMARY KEY, [Resource] nvarchar(255) NOT NULL);
        DECLARE @count int = 0, @ord int = 0, @code int = 0, @name nvarchar(255), @wait int, @round int, @new int;

        """;

    /// <summary>How often the sheets are listed again before the change is refused: each time somebody submitted another one during the wait.</summary>
    private const int MaxSheetRounds = 5;

    /// <summary>
    /// The sheets in review in the months of the change that show a number of the lists: by a methodology (the original of any sheet of a document
    /// with its results, as in the question about locked months) or by a formula on the sheet or its copy. Their locks are those of
    /// <see cref="SheetEditGate"/>, shared like the lock of an edit: an approval holds its sheet alone from its first action to its commit.
    /// Taken in one order, with one time for all of them, and stopped at the first refusal. Then they are listed again until none is new: one
    /// that was submitted while another was waited for can be approved too. After more than <see cref="MaxSheetRounds"/> lists with something
    /// new the change is refused like after a long wait.
    /// </summary>
    private static readonly string TakeSheets = $"""

        SELECT @round = 0, @new = CASE WHEN EXISTS (SELECT 1 FROM @read) OR EXISTS (SELECT 1 FROM @formulaSheets) THEN 1 ELSE 0 END;
        WHILE @new > 0 AND @code >= 0
        BEGIN
            INSERT INTO @sheets ([Resource])
            SELECT {SubmittedSheet}
              FROM wf.ApprovalState AS s
              JOIN doc.Document AS d ON d.Id = s.DocumentId
              JOIN doc.Period AS p ON p.ProjectId = d.ProjectId AND p.PeriodKey = s.PeriodKey
             WHERE s.Status = @Submitted
               AND p.PeriodEnd >= @From AND (@To IS NULL OR p.PeriodStart < @To)
               AND (s.SheetDefId IN (SELECT f.SheetDefId FROM @formulaSheets AS f)
                    OR (s.SheetCopyId IS NULL
                        AND EXISTS (SELECT 1 FROM @read AS v
                                      JOIN calc.CalculationResult AS r ON r.PeriodKey = s.PeriodKey AND r.DocumentId = s.DocumentId
                                                                       AND r.MethodologyVersionId = v.Id)))
               AND NOT EXISTS (SELECT 1 FROM @sheets AS had WHERE had.[Resource] = {SubmittedSheet})
             ORDER BY s.DocumentId, s.SheetDefId, s.PeriodKey, s.SheetCopyId;

            SET @new = @@ROWCOUNT;
            SELECT @count += @new, @round += 1;
            IF @new > 0 AND @round > @MaxRounds SET @code = {SheetEditGate.LockTimedOut.ToString(CultureInfo.InvariantCulture)};
            WHILE @ord < @count AND @code >= 0
            BEGIN
                SET @ord += 1;
                SELECT @name = [Resource] FROM @sheets WHERE Ord = @ord;
                SET @wait = DATEDIFF(millisecond, SYSUTCDATETIME(), @until);
                IF @wait < 0 SET @wait = 0;
                EXEC @code = sp_getapplock @Resource = @name, @LockMode = 'Shared', @LockOwner = 'Transaction', @LockTimeout = @wait;
            END;
        END;

        """;

    /// <summary>
    /// After the sheets: the months of the change that are not closed, one lock for each row to the end of the transaction. The job that closes a
    /// month writes its row first and commits later; a snapshot shows the month open until then. A closing that comes after waits for the change.
    /// Nothing is locked when nothing reads the lists. The rows are taken by their number, like the job writes them.
    /// </summary>
    /// <remarks>
    /// LOCK_TIMEOUT does not accept a variable - an integer is written into the text (not user input); it is put back before the end. A lock
    /// not had in time is answered like that of a sheet.
    /// </remarks>
    private static string EnterOpenMonths(int timeoutMs) => $"""

        IF @code >= 0 AND (EXISTS (SELECT 1 FROM @read) OR EXISTS (SELECT 1 FROM @formulaSheets))
        BEGIN
            DECLARE @months TABLE (Id int NOT NULL PRIMARY KEY);
            INSERT INTO @months (Id)
            SELECT p.Id FROM doc.Period AS p
             WHERE p.State <> @Closed AND p.PeriodEnd >= @From AND (@To IS NULL OR p.PeriodStart < @To);

            DECLARE @state int;
            SET LOCK_TIMEOUT {timeoutMs.ToString(CultureInfo.InvariantCulture)};
            BEGIN TRY
                SELECT @state = MAX(CAST(p.State AS int))
                  FROM @months AS m
                 INNER LOOP JOIN doc.Period AS p WITH (REPEATABLEREAD, ROWLOCK, FORCESEEK) ON p.Id = m.Id;
            END TRY
            BEGIN CATCH
                SET LOCK_TIMEOUT -1;
                IF ERROR_NUMBER() <> 1222 THROW;
                SET @code = {SheetEditGate.LockTimedOut.ToString(CultureInfo.InvariantCulture)};
            END CATCH;
            SET LOCK_TIMEOUT -1;
        END;

        """;

    /// <summary>
    /// Before <see cref="TakeSheets"/> once more, after the months: without waiting, because whoever holds a sheet may wait for a month held here.
    /// </summary>
    private const string NoMoreWaiting = """

        SET @until = SYSUTCDATETIME();
        """;

    private const string ReturnCode = """

        SET @Result = @code;
        """;

    /// <inheritdoc />
    public Task WaitForApprovalsAsync(GasRegistryIds ids, DateOnly from, DateOnly? to, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        return WaitForApprovalsAsync([.. ids.All], from, to, ct);
    }

    /// <inheritdoc />
    public async Task WaitForApprovalsAsync(
        IReadOnlyCollection<int> registryDefIds, DateOnly from, DateOnly? to, CancellationToken ct, TimeSpan? atMost = null)
    {
        ArgumentNullException.ThrowIfNull(registryDefIds);
        var transaction = db.Database.CurrentTransaction
                          ?? throw new InvalidOperationException("The locks of the sheets end with the transaction: outside one they protect nothing.");
        List<int> registryIds = [.. registryDefIds.Distinct()];
        var versions = await ReadingVersionsAsync(registryIds, ct).ConfigureAwait(false);
        var timeout = (policy ?? SheetEditGatePolicy.Default).LockTimeout;
        if (atMost is { } shorter && shorter < timeout)
        {
            timeout = shorter;
        }

        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        command.CommandText = EnterSheets + TakeSheets + EnterOpenMonths((int)Math.Min(int.MaxValue, timeout.TotalMilliseconds))
                              + NoMoreWaiting + TakeSheets + ReturnCode;
        command.Parameters.Add(new SqlParameter("@MaxRounds", SqlDbType.Int) { Value = MaxSheetRounds });
        command.Parameters.Add(new SqlParameter("@Closed", SqlDbType.TinyInt) { Value = (byte)PeriodState.Closed });
        command.Parameters.Add(new SqlParameter("@Registries", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(registryIds) });
        command.Parameters.Add(new SqlParameter("@Versions", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(versions) });
        command.Parameters.Add(new SqlParameter("@TemplateFormula", SqlDbType.TinyInt) { Value = RegistryUse.TemplateFormulaSource });
        command.Parameters.Add(new SqlParameter("@Submitted", SqlDbType.TinyInt) { Value = (byte)DocumentStatus.Submitted });
        command.Parameters.Add(new SqlParameter("@From", SqlDbType.Date) { Value = from.ToDateTime(TimeOnly.MinValue) });
        command.Parameters.Add(new SqlParameter("@To", SqlDbType.Date) { Value = to is { } end ? end.ToDateTime(TimeOnly.MinValue) : DBNull.Value });
        command.Parameters.Add(new SqlParameter("@LockTimeout", SqlDbType.Int) { Value = (int)Math.Min(int.MaxValue, timeout.TotalMilliseconds) });
        var result = new SqlParameter("@Result", SqlDbType.Int) { Direction = ParameterDirection.Output };
        command.Parameters.Add(result);

        // Longer than both waits: the server answers with its code before the client gives up.
        command.CommandTimeout = (2 * (int)Math.Ceiling(timeout.TotalSeconds)) + 30;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        var code = (int)result.Value!;
        if (code is SheetEditGate.LockTimedOut or SheetEditGate.LockDeadlockVictim)
        {
            throw new ConcurrencyConflictException(
                ErrorCodes.SheetBusy,
                "A sheet calculated from these data is being approved, or its month closed: nothing is written, try again in a moment.",
                new Dictionary<string, object?> { ["messageKey"] = GasCompositionRules.BeingApprovedKey });
        }

        if (code < 0)
        {
            throw new InvalidOperationException($"Could not take the lock of a sheet in review: sp_getapplock returned {code}.");
        }
    }

    /// <summary>
    /// Locked months with results of the methodologies, live or in the archive, and with archived tables of a template formula. A year that was moved to
    /// the archive has neither results nor tables among the live ones, but its approvals and its periods stay where they were. One command: the live
    /// months are asked before the archive, so a month that is moved there meanwhile is in the second answer.
    /// </summary>
    /// <remarks>
    /// First one look for each version and month: a version without a result in a month is not asked for again, so a list nobody used costs no look at a
    /// document. In the months left the first locked document that read a list answers. The approvals are read once, not for each document of each
    /// month: in a month that is not closed only the approved documents are looked at, and in a project without a current run in the month none.
    /// Such a document is passed over by one look for each version used in that month, and only one that has such results, perhaps of older runs, is
    /// asked for those of its current run. So the price follows the months,
    /// the versions and, where the versions were used, the documents, not the results. A month with the mark of a finished copy is read in the
    /// archive, any other among the live results, as in <c>arc.v_CalcResultEff</c>. Archived tables count in any
    /// copy: one that a broken move left behind can lock a month too many, never one too few. The parts are kept in temporary tables, not in table
    /// variables: the server then knows how many rows they have, and joins the documents and the periods once instead of for each row.
    /// <para>
    /// H05: a row with <see cref="CameBack"/> says that a return from the archive took its copy away since the question began. The run of the return
    /// notes its last month in the transaction that empties the archive, so this part sees both or neither.
    /// </para>
    /// </remarks>
    private Task<List<FoundLock>> OtherLocksAsync(List<int> registryIds, List<int> versions, TimeSpan sinceAsked, CancellationToken ct)
    {
        // A little more than measured: the times of the server are rounded.
        var ago = (int)sinceAsked.TotalMilliseconds + 100;
        var ids = JsonSerializer.Serialize(registryIds);
        var read = JsonSerializer.Serialize(versions);
        const byte closed = (byte)PeriodState.Closed;
        const byte approved = (byte)DocumentStatus.Approved;
        return db.Database
            .SqlQuery<FoundLock>($"""
                SET NOCOUNT ON;
                DECLARE @asked datetime2(3) = DATEADD(millisecond, -{ago}, SYSUTCDATETIME());
                DECLARE @read TABLE (Id int NOT NULL PRIMARY KEY);
                INSERT INTO @read (Id) SELECT DISTINCT CAST(j.[value] AS int) FROM OPENJSON({read}) AS j;
                CREATE TABLE #used (PeriodKey int NOT NULL, Id int NOT NULL, PRIMARY KEY (PeriodKey, Id));
                INSERT INTO #used (PeriodKey, Id)
                SELECT k.PeriodKey, v.Id
                  FROM (SELECT DISTINCT p.PeriodKey FROM doc.Period AS p) AS k
                 CROSS JOIN @read AS v
                 WHERE NOT EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS m WHERE m.PeriodKey = k.PeriodKey)
                   AND EXISTS (SELECT 1 FROM calc.CalculationResult AS r WITH (FORCESEEK (IX_CalculationResult_Version (MethodologyVersionId, PeriodKey)))
                                WHERE r.MethodologyVersionId = v.Id AND r.PeriodKey = k.PeriodKey);

                SELECT DISTINCT s.PeriodKey, d.ProjectId, s.DocumentId
                  INTO #approved
                  FROM wf.ApprovalState AS s
                  JOIN doc.Document AS d ON d.Id = s.DocumentId
                 WHERE s.SheetCopyId IS NULL AND s.Status = {approved} AND s.PeriodKey IN (SELECT v.PeriodKey FROM #used AS v);
                CREATE UNIQUE CLUSTERED INDEX IX_approved ON #approved (PeriodKey, ProjectId, DocumentId);

                DECLARE @locked TABLE (PeriodKey int NOT NULL, PeriodStart date NOT NULL, PeriodEnd date NOT NULL, Closed bit NOT NULL);
                INSERT INTO @locked (PeriodKey, PeriodStart, PeriodEnd, Closed)
                SELECT p.PeriodKey, p.PeriodStart, p.PeriodEnd, 1
                  FROM (SELECT DISTINCT PeriodKey FROM #used) AS k
                  JOIN doc.Period AS p ON p.PeriodKey = k.PeriodKey
                 CROSS APPLY (SELECT TOP (1) 1 AS Found FROM doc.Document AS d
                               WHERE d.ProjectId = p.ProjectId
                                 AND EXISTS (SELECT 1
                                              FROM #used AS v
                                              JOIN calc.CalculationResult AS r WITH (FORCESEEK (IX_CalculationResult_Lookup (PeriodKey, DocumentId, MethodologyVersionId)))
                                                ON r.PeriodKey = p.PeriodKey AND r.DocumentId = d.Id AND r.MethodologyVersionId = v.Id
                                             WHERE v.PeriodKey = p.PeriodKey)
                                 AND EXISTS (SELECT 1
                                              FROM calc.CalculationRun AS n WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                                              JOIN calc.CalculationResult AS r WITH (FORCESEEK (IX_CalculationResult_DocRun (DocumentId, PeriodKey, CalculationRunId)))
                                                ON r.PeriodKey = p.PeriodKey AND r.DocumentId = d.Id AND r.CalculationRunId = n.Id
                                             WHERE n.ProjectId = p.ProjectId AND n.PeriodKey = p.PeriodKey AND n.Status = N'Current'
                                               AND (n.DocumentId = d.Id OR n.DocumentId IS NULL)
                                               AND r.MethodologyVersionId IN (SELECT v.Id FROM #used AS v WHERE v.PeriodKey = p.PeriodKey))) AS f
                 WHERE p.State = {closed}
                   AND EXISTS (SELECT 1 FROM calc.CalculationRun AS n WHERE n.ProjectId = p.ProjectId AND n.PeriodKey = p.PeriodKey AND n.Status = N'Current')
                 UNION ALL
                SELECT p.PeriodKey, p.PeriodStart, p.PeriodEnd, 0
                  FROM (SELECT DISTINCT PeriodKey FROM #used) AS k
                  JOIN doc.Period AS p ON p.PeriodKey = k.PeriodKey
                 CROSS APPLY (SELECT TOP (1) 1 AS Found FROM #approved AS s
                               WHERE s.ProjectId = p.ProjectId AND s.PeriodKey = p.PeriodKey
                                 AND EXISTS (SELECT 1
                                              FROM #used AS v
                                              JOIN calc.CalculationResult AS r WITH (FORCESEEK (IX_CalculationResult_Lookup (PeriodKey, DocumentId, MethodologyVersionId)))
                                                ON r.PeriodKey = p.PeriodKey AND r.DocumentId = s.DocumentId AND r.MethodologyVersionId = v.Id
                                             WHERE v.PeriodKey = p.PeriodKey)
                                 AND EXISTS (SELECT 1
                                              FROM calc.CalculationRun AS n WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                                              JOIN calc.CalculationResult AS r WITH (FORCESEEK (IX_CalculationResult_DocRun (DocumentId, PeriodKey, CalculationRunId)))
                                                ON r.PeriodKey = p.PeriodKey AND r.DocumentId = s.DocumentId AND r.CalculationRunId = n.Id
                                             WHERE n.ProjectId = p.ProjectId AND n.PeriodKey = p.PeriodKey AND n.Status = N'Current'
                                               AND (n.DocumentId = s.DocumentId OR n.DocumentId IS NULL)
                                               AND r.MethodologyVersionId IN (SELECT v.Id FROM #used AS v WHERE v.PeriodKey = p.PeriodKey))) AS f
                 WHERE p.State <> {closed}
                   AND EXISTS (SELECT 1 FROM calc.CalculationRun AS n WHERE n.ProjectId = p.ProjectId AND n.PeriodKey = p.PeriodKey AND n.Status = N'Current');

                SELECT a.PeriodKey, a.DocumentId, a.SheetDefId, a.SheetCopyId
                  INTO #archived
                  FROM (SELECT DISTINCT r.PeriodKey, r.DocumentId, CAST(NULL AS int) AS SheetDefId, CAST(NULL AS bigint) AS SheetCopyId
                          FROM arc.CalculationResult AS r
                         WHERE r.MethodologyVersionId IN (SELECT v.Id FROM @read AS v)
                           AND EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS m WHERE m.PeriodKey = r.PeriodKey)
                         UNION ALL
                        SELECT DISTINCT i.PeriodKey, i.DocumentId, t.SheetDefId, i.SheetCopyId
                          FROM cfg.RegistryUse AS u
                          JOIN cfg.FormulaDef AS f ON f.Id = u.SourceId AND f.IsDeleted = 0
                          JOIN cfg.TableDef AS t ON t.Id = f.TableDefId
                          JOIN arc.TableInstance AS i ON i.TableDefId = t.Id
                         WHERE u.SourceKind = {RegistryUse.TemplateFormulaSource}
                           AND u.RegistryDefId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({ids}) AS j)) AS a;

                SELECT l.PeriodKey, l.PeriodStart, l.PeriodEnd, l.Closed FROM @locked AS l
                 UNION ALL
                SELECT DISTINCT p.PeriodKey, p.PeriodStart, p.PeriodEnd, CAST(CASE WHEN p.State = {closed} THEN 1 ELSE 0 END AS bit) AS Closed
                  FROM #archived AS used
                  JOIN doc.Document AS d ON d.Id = used.DocumentId
                  JOIN doc.Period AS p ON p.ProjectId = d.ProjectId AND p.PeriodKey = used.PeriodKey
                 WHERE p.State = {closed}
                    OR EXISTS (SELECT 1 FROM wf.ApprovalState AS s
                                WHERE s.DocumentId = used.DocumentId AND s.PeriodKey = used.PeriodKey AND s.Status = {approved}
                                  AND ((used.SheetDefId IS NULL AND s.SheetCopyId IS NULL)
                                       OR (s.SheetDefId = used.SheetDefId
                                           AND (s.SheetCopyId = used.SheetCopyId OR (s.SheetCopyId IS NULL AND used.SheetCopyId IS NULL)))))
                 UNION ALL
                SELECT {CameBack}, CAST('00010101' AS date), CAST('00010101' AS date), CAST(0 AS bit)
                 WHERE EXISTS (SELECT 1 FROM itg.ArchiveRun AS b
                                WHERE b.Direction = N'FromArchive' AND b.LastDonePeriodKey = b.ToPeriodKey
                                  AND (b.Status = N'Running' OR b.FinishedAt >= @asked))
                """)
            .ToListAsync(ct);
    }

    /// <summary>Not a month: a year came back from the archive while the question ran.</summary>
    private const int CameBack = 0;

    /// <summary>A locked month.</summary>
    private sealed record FoundLock(int PeriodKey, DateOnly PeriodStart, DateOnly PeriodEnd, bool Closed);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> ListDependentYearsAsync(GasRegistryIds ids, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var rows = await (await DependentsAsync(ids, ct).ConfigureAwait(false))
            .Select(r => new { r.RegistryDefId, r.PeriodKey })
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows
            .GroupBy(r => r.RegistryDefId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<int>)[.. g.Select(r => r.PeriodKey / 100).Distinct().Order()]);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GasDependentDocument>> ListDependentDocumentsAsync(GasRegistryIds ids, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var rows = await (await DependentsAsync(ids, ct).ConfigureAwait(false)).ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.Select(r => new GasDependentDocument(r.RegistryDefId, r.ProjectId, r.DocumentId, r.PeriodKey))];
    }

    /// <summary>Open and grace months of documents calculated from a list of the gas composition: by a methodology or by a template formula.</summary>
    private async Task<IQueryable<DependentRow>> DependentsAsync(GasRegistryIds ids, CancellationToken ct)
    {
        var registryIds = ids.All.ToList();
        var byMethodology =
            from use in db.RegistryUses.AsNoTracking().Named()
            where use.SourceKind == RegistryUse.MethodologyVersionSource && registryIds.Contains(use.RegistryDefId)
            join result in db.CalculationResults.AsNoTracking() on use.SourceId equals result.MethodologyVersionId
            join run in db.CalculationRuns.AsNoTracking() on result.CalculationRunId equals run.Id
            where run.Status == CalculationRun.CurrentStatus
            select new { use.RegistryDefId, result.DocumentId, result.PeriodKey };
        var byFormula = (await RegistryImpactStore.FormulaReadersAsync(db, registryIds, ct).ConfigureAwait(false))
            .Select(r => new { r.RegistryDefId, DocumentId = (long?)r.DocumentId, r.PeriodKey });
        return from read in byMethodology.Union(byFormula)
               join document in db.Documents.AsNoTracking() on read.DocumentId equals document.Id
               join period in db.Periods.AsNoTracking()
                   on new { document.ProjectId, read.PeriodKey } equals new { period.ProjectId, PeriodKey = period.PeriodKeyValue }
               where period.State == PeriodState.Open || period.State == PeriodState.Grace
               select new DependentRow
               {
                   RegistryDefId = read.RegistryDefId, ProjectId = document.ProjectId, DocumentId = document.Id, PeriodKey = read.PeriodKey,
               };
    }

    /// <summary>Row of <see cref="DependentsAsync"/>: property names, so EF translates what is composed over it.</summary>
    private sealed class DependentRow
    {
        public int RegistryDefId { get; init; }

        public int ProjectId { get; init; }

        public long DocumentId { get; init; }

        public int PeriodKey { get; init; }
    }

    /// <inheritdoc />
    public async Task<int> MaxStreamIdAsync(GasRegistryIds ids, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var fields = await FieldsAsync(ids.Stream, ct).ConfigureAwait(false);
        var field = fields.GetValueOrDefault(FlertCompositionSchema.StreamLegacyId);
        var max = await (
                from v in db.RegistryValues.AsNoTracking()
                where v.RegistryFieldDefId == field
                join e in db.RegistryEntries.AsNoTracking() on v.RegistryEntryId equals e.Id
                where e.RegistryDefId == ids.Stream
                select v.ValueNumeric)
            .MaxAsync(ct)
            .ConfigureAwait(false);
        return (int)(max ?? 0m);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ListCodesAsync(int registryDefId, string prefix, CancellationToken ct)
        => await db.RegistryEntries.AsNoTracking()
            .Where(e => e.RegistryDefId == registryDefId && e.Code.StartsWith(prefix))
            .Select(e => e.Code)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    private async Task<Dictionary<string, int>> FieldsAsync(int registryDefId, CancellationToken ct)
        => (await db.RegistryFieldDefs.AsNoTracking()
                .Where(f => f.RegistryDefId == registryDefId)
                .Select(f => new { f.Code, f.Id })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToDictionary(f => f.Code, f => f.Id, StringComparer.Ordinal);

    private async Task<ILookup<long, Ecr.Domain.Entities.Dictionaries.RegistryValue>> ValuesAsync(int registryDefId, CancellationToken ct)
        => (await (
                    from v in db.RegistryValues.AsNoTracking()
                    join e in db.RegistryEntries.AsNoTracking() on v.RegistryEntryId equals e.Id
                    where e.RegistryDefId == registryDefId && !e.IsDeleted
                    select v)
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToLookup(v => v.RegistryEntryId);

    /// <summary>Значення одного запису за кодом поля.</summary>
    private sealed class Row
    {
        private readonly Dictionary<int, Ecr.Domain.Entities.Dictionaries.RegistryValue> _byField;
        private readonly Dictionary<string, int> _fields;

        public Row(IEnumerable<Ecr.Domain.Entities.Dictionaries.RegistryValue> values, Dictionary<string, int> fields)
        {
            _byField = values.GroupBy(v => v.RegistryFieldDefId).ToDictionary(g => g.Key, g => g.First());
            _fields = fields;
        }

        public Row(ILookup<long, Ecr.Domain.Entities.Dictionaries.RegistryValue> values, Dictionary<string, int> fields, long entryId)
            : this(values[entryId], fields)
        {
        }

        private Ecr.Domain.Entities.Dictionaries.RegistryValue? Of(string code)
            => _fields.TryGetValue(code, out var id) ? _byField.GetValueOrDefault(id) : null;

        public string? Text(string code) => Of(code)?.ValueString;

        public decimal? Number(string code) => Of(code)?.ValueNumeric;

        public bool? Bool(string code) => Of(code)?.ValueBool;

        public long? Ref(string code) => Of(code)?.ValueRefEntryId;
    }
}
