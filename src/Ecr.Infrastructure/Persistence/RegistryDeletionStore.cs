using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Deletion;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ 29.11 (P-1129-REGDEL): спільний замок прив'язки проти архівування/видалення довідника (<see cref="IRegistryBindingLock"/>).
/// </summary>
/// <remarks>
/// ⛔ Ресурс — той самий, що бере <see cref="RegistryDeletionStore.ReadFactsAsync"/> у транзакції архівування й видалення
/// (<see cref="RegistryDeletionStore.LockResource"/>, <c>Exclusive</c>); тут <c>Shared</c> з власником-транзакцією:
/// прив'язка, що прийшла під час видалення, чекає його кінця й перечитує довідник (його вже немає → 422), а видалення,
/// що прийшло під час прив'язки, чекає її коміту й бачить нову колонку блокером.
/// </remarks>
public sealed class RegistryBindingLock(EcrDbContext db) : IRegistryBindingLock
{
    /// <inheritdoc />
    public async Task<bool> EnterBindAsync(int registryDefId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("The registry binding lock is taken only in an open write transaction.");
        }

        await db.Database.ExecuteSqlAsync($"""
            DECLARE @r int;
            EXEC @r = sys.sp_getapplock @Resource = N'ecr.registry-deletion', @LockMode = N'Shared',
                                        @LockOwner = N'Transaction', @LockTimeout = 30000;
            IF @r < 0 THROW 51000, N'Registry binding lock timeout.', 1;
            """, ct).ConfigureAwait(false);

        var active = await db.Database.SqlQuery<bool>($"""
            SELECT d.IsActive AS Value FROM cfg.RegistryDef AS d WHERE d.Id = {registryDefId}
            """).ToListAsync(ct).ConfigureAwait(false);
        return active.Count == 1 && active[0];
    }
}

/// <summary>
/// ✎ 29.11 (P-1129-REGDEL): факти, архівування й остаточне видалення довідника (<see cref="IRegistryDeletionStore"/>).
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Посилання читаються з КАТАЛОГУ бази, а не з переліку в коді: кожен зовнішній ключ на <c>cfg.RegistryDef</c>,
/// <c>cfg.RegistryFieldDef</c>, <c>cfg.RegistryKeyDef</c>, <c>cfg.RegistryLevelDef</c>, <c>dic.RegistryEntry</c> і кожен
/// стовпець <c>*RegistryDefId</c>/<c>*RegistryEntryId</c> без ключа (<c>cfg.ColumnDef.LookupRegistryDefId</c> БУДЬ-ЯКОЇ
/// версії шаблону, включно з чернетками; <c>arc.*</c>). Рядок, що не належить самому довіднику
/// (<see cref="Owned"/>), — блокер. Нова таблиця з посиланням блокує видалення без правки цього файлу (fail closed).
/// </para>
/// <para>
/// ⚠ Історія темпоральних таблиць (<c>dic.RegistryEntryHistory</c>, <c>dic.RegistryValueHistory</c>) і журнали
/// <c>aud.*</c> лишаються — так само, як у видаленні проєкту й документа: системна історія і аудит незмінні, а
/// вимкнення <c>SYSTEM_VERSIONING</c> — DDL, якого служба не має.
/// </para>
/// </remarks>
public sealed class RegistryDeletionStore(EcrDbContext db) : IRegistryDeletionStore
{
    /// <summary>Ресурс замка застосунку архівування/видалення (Exclusive) і прив'язок (Shared, <see cref="RegistryBindingLock"/>).</summary>
    public const string LockResource = "ecr.registry-deletion";

    /// <summary>Стеля підрахунку одного блокера (для переліку досить).</summary>
    private const int CountCap = 1000;

    private const string Entries = "(SELECT e.Id FROM dic.RegistryEntry AS e WHERE e.RegistryDefId = @id)";

    /// <summary>
    /// Власні рядки довідника: <c>схема.таблиця.стовпець</c> → умова (псевдонім <c>r</c>), за якої рядок, що посилається
    /// на довідник (чи його запис, поле, ключ, рівень), належить самому довіднику і видаляється разом із ним.
    /// Стовпця тут немає — кожен його рядок-посилання є блокером.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, string> Owned = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["cfg.RegistryFieldDef.RegistryDefId"] = "1 = 1",
        ["cfg.RegistryFieldDef.RefRegistryDefId"] = "r.RegistryDefId = @id", // ієрархія на себе
        ["cfg.RegistryFieldDef.LevelId"] = "r.RegistryDefId = @id",
        ["cfg.RegistryKeyDef.RegistryDefId"] = "1 = 1",
        ["cfg.RegistryKeyField.RegistryKeyDefId"] = "1 = 1",
        ["cfg.RegistryKeyField.RegistryFieldDefId"] = "1 = 1",
        ["cfg.RegistryRuleDef.RegistryDefId"] = "1 = 1",
        ["cfg.RegistryLevelDef.RegistryDefId"] = "1 = 1",
        ["cfg.RegistryImportProfile.RegistryDefId"] = "1 = 1",
        ["cfg.RegistryDefinitionDraft.RegistryDefId"] = "1 = 1",
        // Ребро «правило ЦЬОГО довідника читає цей довідник» — своє; ребро формули, методології чи чужого правила — ні.
        ["cfg.RegistryUse.RegistryDefId"] =
            // An implicit use repeats a substance, a constant or a row filter: those block in their own right and are named to the user.
            "(r.SourceKind = 2 AND r.SourceId IN (SELECT x.Id FROM cfg.RegistryRuleDef AS x WHERE x.RegistryDefId = @id)) OR "
            // Template formulas are named one by one, only the live ones (FormulaUsesAsync); the rows of the others go with the registry.
            + "r.SourceKind = 0 OR "
            + MethodologyImplicitRegistryUses.IsImplicitSql,
        ["dic.RegistryEntry.RegistryDefId"] = "1 = 1",
        ["dic.RegistryEntry.ParentEntryId"] = "r.RegistryDefId = @id",
        ["dic.RegistryEntry.LevelId"] = "r.RegistryDefId = @id",
        ["dic.RegistryEntryKey.RegistryEntryId"] = "1 = 1",
        // ✎ R3 AC-7: зовнішні ключі ВЛАСНИХ записів (лишок синку після перемикання на Local) видаляються разом із записами;
        // довідник, що синхронізується зараз (SourceKind ≠ Local), і так системний — відмова.
        ["dic.RegistryExternalKey.RegistryEntryId"] = "1 = 1",
        ["dic.RegistryEntryKey.RegistryKeyDefId"] = "1 = 1",
        ["dic.RegistryValue.RegistryEntryId"] = "1 = 1",
        ["dic.RegistryValue.RegistryFieldDefId"] = "1 = 1",
        ["dic.RegistryValue.ValueRefEntryId"] = "r.RegistryEntryId IN " + Entries,
        ["dic.RegistryEntryLink.LeftEntryId"] = "r.RightEntryId IN " + Entries,
        ["dic.RegistryEntryLink.RightEntryId"] = "r.LeftEntryId IN " + Entries,
    };

    /// <summary>Стовпці, без яких перелік посилань неповний: їх відсутність у каталозі — відмова, а не «нуль посилань».</summary>
    private static readonly string[] Sentinels =
    [
        "cfg.ColumnDef.LookupRegistryDefId", "dic.RegistryEntry.RegistryDefId", "cfg.HeaderFieldDef.LookupRegistryDefId",
        "calc.CalculationResult.SubstanceEntryId", // R3 №2: стовпець запису без FK і без «Registry» в імені
    ];

    /// <summary>
    /// Стовпці-посилання на довідник з каталогу бази (<c>Schema</c>, <c>Table</c>, <c>Column</c>, <c>Target</c>): кожен FK на
    /// <c>cfg.RegistryDef</c>/поля/ключі/рівні/<c>dic.RegistryEntry</c>, плюс кожен стовпець <c>*RegistryDefId</c>
    /// (ціль — довідник) і <c>*EntryId</c> (ціль — запис довідника; R3 №2: <c>SubstanceEntryId</c> розрахунків і архіву
    /// ключа не мають) поза історією темпоральних таблиць і <c>aud.*</c>.
    /// </summary>
    /// <remarks>Сторож <c>RegistryDeletionApiTests.Каталог_стовпців_посилань_збігається_з_переліком</c> тримає перелік.</remarks>
    public const string ReferenceColumnsSql = """
        SELECT DISTINCT ps.name AS [Schema], pt.name AS [Table], pc.name AS [Column],
               CASE rt.name WHEN N'RegistryDef' THEN N'def' WHEN N'RegistryEntry' THEN N'entry'
                            WHEN N'RegistryFieldDef' THEN N'field' WHEN N'RegistryKeyDef' THEN N'key'
                            ELSE N'level' END AS Target
          FROM sys.foreign_key_columns AS fkc
          JOIN sys.tables AS pt ON pt.object_id = fkc.parent_object_id
          JOIN sys.schemas AS ps ON ps.schema_id = pt.schema_id
          JOIN sys.columns AS pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
          JOIN sys.tables AS rt ON rt.object_id = fkc.referenced_object_id
          JOIN sys.schemas AS rs ON rs.schema_id = rt.schema_id
         WHERE (rs.name = N'cfg' AND rt.name IN (N'RegistryDef', N'RegistryFieldDef', N'RegistryKeyDef', N'RegistryLevelDef'))
            OR (rs.name = N'dic' AND rt.name = N'RegistryEntry')
        UNION
        SELECT s.name, t.name, c.name, CASE WHEN c.name LIKE N'%RegistryDefId' THEN N'def' ELSE N'entry' END
          FROM sys.columns AS c
          JOIN sys.tables AS t ON t.object_id = c.object_id
          JOIN sys.schemas AS s ON s.schema_id = t.schema_id
         WHERE t.is_ms_shipped = 0 AND t.temporal_type <> 1 AND s.name <> N'aud'
           AND (c.name LIKE N'%RegistryDefId' OR c.name LIKE N'%EntryId')
        """;

    /// <inheritdoc />
    public async Task<RegistryDeletionFacts?> ReadFactsAsync(string code, bool lockForChange, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);

        if (lockForChange)
        {
            // ⛔ Архівування/видалення довідників — по одному: два паралельні видалення не бачать «посилань» одне одного.
            await db.Database.ExecuteSqlAsync($"""
                DECLARE @r int;
                EXEC @r = sys.sp_getapplock @Resource = N'ecr.registry-deletion', @LockMode = N'Exclusive',
                                            @LockOwner = N'Transaction', @LockTimeout = 30000;
                IF @r < 0 THROW 51000, N'Registry deletion lock timeout.', 1;
                """, ct).ConfigureAwait(false);

            // F424: the row itself is locked, by its key. Searched by the code alone it is answered by the index of codes, and only the
            // entry of that index is locked: a save of a record, which holds the definition by Id, did not wait for the archiving.
            var locked = await db.Database.SqlQuery<int>($"""
                SELECT d.Id AS Value FROM cfg.RegistryDef AS d WITH (UPDLOCK, HOLDLOCK, FORCESEEK)
                 WHERE d.Id = (SELECT x.Id FROM cfg.RegistryDef AS x WHERE x.Code = {code})
                """).ToListAsync(ct).ConfigureAwait(false);
            if (locked.Count == 0)
            {
                return null;
            }
        }

        var def = await db.RegistryDefs.AsNoTracking()
            .Where(d => d.Code == code)
            .Select(d => new { d.Id, d.Code, d.NameL10n, d.IsActive, d.SourceKind, d.DeletionPolicy, d.SystemRole })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (def is null)
        {
            return null;
        }

        var counts = await CountsAsync(def.Id, ct).ConfigureAwait(false);
        // ✎ no-hardcode-templates PR6: «виведений» — політика довідника (дані), не перелік кодів.
        var live = def.DeletionPolicy == RegistryDeletionPolicy.Retired ? await LiveVersionsAsync(ct).ConfigureAwait(false) : null;
        var references = await ReferencesAsync(def.Id, lockForChange, live is not null, ct).ConfigureAwait(false);
        var texts = await TextsAsync(def.Id, def.Code, lockForChange, live, ct).ConfigureAwait(false);
        var reported = live is null ? [] : await ReportedUsesAsync(def.Id, ct).ConfigureAwait(false);

        return new RegistryDeletionFacts(
            def.Id, def.Code, def.NameL10n, !def.IsActive, def.SourceKind, counts, references, texts, reported,
            def.DeletionPolicy, def.SystemRole);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ArchivedRegistryDto>> ListArchivedAsync(CancellationToken ct)
    {
        // ⚠ Неактивний реєстр групи дозволів чи прихований реєстр типу дозволу — не «архів» довідника.
        var rows = await db.RegistryDefs.AsNoTracking()
            .Where(d => !d.IsActive)
            .Where(d => !db.PermitGroups.Any(g => g.RegistryDefId == d.Id))
            .Where(d => !db.PermitTypeDefs.Any(t => t.HeaderRegistryDefId == d.Id))
            .Where(d => !db.PermitTypeTables.Any(t => t.RegistryDefId == d.Id))
            .OrderBy(d => d.Code)
            .Select(d => new { d.Id, d.Code, d.NameL10n })
            .ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.Select(r => new ArchivedRegistryDto(r.Id, r.Code, r.NameL10n))];
    }

    /// <inheritdoc />
    public Task SetArchivedAsync(int registryDefId, bool archived, CancellationToken ct)
    {
        // F424: the version too. A save that read the registry before and waited for this transaction compares it and is refused.
        var active = !archived;
        return db.RegistryDefs.Where(d => d.Id == registryDefId)
            .ExecuteUpdateAsync(
                s => s.SetProperty(d => d.IsActive, active).SetProperty(d => d.DefinitionVersion, d => d.DefinitionVersion + 1), ct);
    }

    /// <inheritdoc />
    public async Task<RegistryDeletionCounts> PurgeAsync(int registryDefId, CancellationToken ct)
    {
        var counts = await CountsAsync(registryDefId, ct).ConfigureAwait(false);
        var policy = await db.RegistryDefs.AsNoTracking().Where(d => d.Id == registryDefId).Select(d => (RegistryDeletionPolicy?)d.DeletionPolicy)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var deadUses = string.Empty;
        if (policy == RegistryDeletionPolicy.Retired)
        {
            // ✎ P4: ребра неживих версій (їх тримає FK) — з довідником; живе ребро лишається й валить DELETE на 547.
            deadUses = $"DELETE r FROM cfg.RegistryUse AS r WHERE r.RegistryDefId = @id AND {DeadUse};";
            var dead = (await ReportedUsesAsync(registryDefId, ct).ConfigureAwait(false)).Sum(u => u.Count);
            counts = counts with { RegistryUses = counts.RegistryUses + dead };
        }

        try
        {
            // ⚠ Порядок — від листків до кореня; рядок, якого немає у фактах (нове посилання), валить DELETE на FK 547,
            // і транзакція викликача відкочується цілком.
#pragma warning disable EF1002 // ⚠ Інтерпольовано лише константу Entries; значення — параметром.
            await db.Database.ExecuteSqlRawAsync(
                $"""
                DELETE FROM cfg.RegistryUse
                 WHERE SourceKind = 2 AND SourceId IN (SELECT x.Id FROM cfg.RegistryRuleDef AS x WHERE x.RegistryDefId = @id);
                DELETE r FROM cfg.RegistryUse AS r WHERE r.RegistryDefId = @id AND {MethodologyImplicitRegistryUses.IsImplicitSql};
                DELETE r FROM cfg.RegistryUse AS r
                 WHERE r.RegistryDefId = @id AND r.SourceKind = 0 AND r.SourceId NOT IN ({SourceBindingDropSql.LiveTemplateFormulas});
                {deadUses}
                DELETE FROM dic.RegistryEntryKey WHERE RegistryEntryId IN {Entries};
                DELETE FROM dic.RegistryExternalKey WHERE RegistryEntryId IN {Entries};
                DELETE FROM dic.RegistryEntryLink WHERE LeftEntryId IN {Entries} OR RightEntryId IN {Entries};
                DELETE FROM dic.RegistryValue WHERE RegistryEntryId IN {Entries};
                DELETE FROM dic.RegistryEntry WHERE RegistryDefId = @id;
                DELETE FROM cfg.RegistryKeyField
                 WHERE RegistryKeyDefId IN (SELECT k.Id FROM cfg.RegistryKeyDef AS k WHERE k.RegistryDefId = @id);
                DELETE FROM cfg.RegistryKeyDef WHERE RegistryDefId = @id;
                DELETE FROM cfg.RegistryRuleDef WHERE RegistryDefId = @id;
                DELETE FROM cfg.RegistryImportProfile WHERE RegistryDefId = @id;
                DELETE FROM cfg.RegistryDefinitionDraft WHERE RegistryDefId = @id;
                DELETE FROM cfg.RegistryFieldDef WHERE RegistryDefId = @id;
                DELETE FROM cfg.RegistryLevelDef WHERE RegistryDefId = @id;
                DELETE FROM sec.ResourceGrant WHERE ResourceKind = 4 AND ResourceId = @id;
                DELETE FROM cfg.RegistryDef WHERE Id = @id;
                """,
                [new SqlParameter("@id", registryDefId)],
                ct).ConfigureAwait(false);
#pragma warning restore EF1002
        }
        catch (SqlException ex) when (ex.Number == 547)
        {
            throw new ConcurrencyConflictException(
                "ECR-REG-0409",
                $"Довідник {registryDefId.ToString(CultureInfo.InvariantCulture)} змінився під час видалення (FK: {ex.Message}). Нічого не видалено — повторіть.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REG-0409.registryChangedDuringPurge",
                    ["registryDefId"] = registryDefId.ToString(CultureInfo.InvariantCulture),
                });
        }

        db.ChangeTracker.Clear();
        return counts;
    }

    /// <summary>
    /// ✎ P4: ребра використання НЕЖИВИХ версій (похідні дані публікації) — для виведеного довідника вони його власні: видаляються
    /// з ним. Жива версія методології чи формула живої версії шаблону — блокер, як доти.
    /// </summary>
    private static readonly string DeadUse =
        $"((r.SourceKind = 1 AND r.SourceId NOT IN ({SourceBindingDropSql.LiveMethodologyVersions}))"
        + $" OR (r.SourceKind = 0 AND r.SourceId NOT IN ({SourceBindingDropSql.LiveTemplateFormulas})))";

    private async Task<LiveVersions> LiveVersionsAsync(CancellationToken ct)
    {
        return new LiveVersions(
            await IdsAsync(SourceBindingDropSql.LiveTemplateFormulas).ConfigureAwait(false),
            await IdsAsync(SourceBindingDropSql.LiveMethodologyVersions).ConfigureAwait(false),
            await IdsAsync(SourceBindingDropSql.LiveFormulaVersions).ConfigureAwait(false));

        async Task<HashSet<int>> IdsAsync(string query)
        {
#pragma warning disable EF1002 // ⚠ Лише константи.
            var ids = await db.Database.SqlQueryRaw<int>($"SELECT q.Id AS Value FROM ({query}) AS q").ToListAsync(ct).ConfigureAwait(false);
#pragma warning restore EF1002
            return [.. ids];
        }
    }

    private async Task<IReadOnlyList<RegistryDeletionBlocker>> ReportedUsesAsync(int id, CancellationToken ct)
    {
#pragma warning disable EF1002 // ⚠ Лише константи; значення — параметром.
        var count = (await db.Database.SqlQueryRaw<long>(
                $"SELECT COUNT_BIG(*) AS Value FROM cfg.RegistryUse AS r WHERE r.RegistryDefId = @id AND {DeadUse} AND NOT {MethodologyImplicitRegistryUses.IsImplicitSql}", new SqlParameter("@id", id))
            .ToListAsync(ct).ConfigureAwait(false)).Single();
#pragma warning restore EF1002
        return count == 0 ? [] : [new RegistryDeletionBlocker("registryUse", "cfg.RegistryUse.RegistryDefId", count)];
    }

    /// <summary>Те, що продукт обчислює (<see cref="SourceBindingDropSql"/>): формули шаблонів, версії методологій, версії з живими рядками формул.</summary>
    private sealed record LiveVersions(HashSet<int> TemplateFormulas, HashSet<int> Methodologies, HashSet<int> FormulaVersions)
    {
        public bool Executes(string? ownerKind, int owner)
            => (ownerKind switch { "T" => TemplateFormulas, "F" => FormulaVersions, _ => Methodologies }).Contains(owner);
    }

    private async Task<RegistryDeletionCounts> CountsAsync(int id, CancellationToken ct)
    {
#pragma warning disable EF1002 // ⚠ Інтерпольовано лише константу Entries; значення — параметром.
#pragma warning disable EF1002 // ⚠ Інтерпольовано лише константу Entries; значення — параметром.
        var rows = await db.Database.SqlQueryRaw<CountsRow>(
            $"""
            SELECT
              (SELECT COUNT_BIG(*) FROM dic.RegistryEntry WHERE RegistryDefId = @id) AS Entries,
              (SELECT COUNT_BIG(*) FROM dic.RegistryValue WHERE RegistryEntryId IN {Entries}) AS [Values],
              (SELECT COUNT_BIG(*) FROM dic.RegistryEntryKey WHERE RegistryEntryId IN {Entries}) AS EntryKeys,
              (SELECT COUNT_BIG(*) FROM dic.RegistryEntryLink WHERE LeftEntryId IN {Entries} OR RightEntryId IN {Entries}) AS EntryLinks,
              (SELECT COUNT_BIG(*) FROM cfg.RegistryFieldDef WHERE RegistryDefId = @id) AS Fields,
              (SELECT COUNT_BIG(*) FROM cfg.RegistryKeyDef WHERE RegistryDefId = @id) AS KeyDefs,
              (SELECT COUNT_BIG(*) FROM cfg.RegistryRuleDef WHERE RegistryDefId = @id) AS Rules,
              (SELECT COUNT_BIG(*) FROM cfg.RegistryLevelDef WHERE RegistryDefId = @id) AS Levels,
              (SELECT COUNT_BIG(*) FROM cfg.RegistryImportProfile WHERE RegistryDefId = @id) AS ImportProfiles,
              (SELECT COUNT_BIG(*) FROM cfg.RegistryUse
                WHERE SourceKind = 2 AND SourceId IN (SELECT x.Id FROM cfg.RegistryRuleDef AS x WHERE x.RegistryDefId = @id)) AS RegistryUses,
              (SELECT COUNT_BIG(*) FROM sec.ResourceGrant WHERE ResourceKind = 4 AND ResourceId = @id) AS Grants,
              (SELECT COUNT_BIG(*) FROM cfg.RegistryDefinitionDraft WHERE RegistryDefId = @id) AS Drafts,
              (SELECT COUNT_BIG(*) FROM dic.RegistryEntryHistory WHERE RegistryDefId = @id)
              + (SELECT COUNT_BIG(*) FROM dic.RegistryValueHistory
                  WHERE RegistryEntryId IN (SELECT h.Id FROM dic.RegistryEntryHistory AS h WHERE h.RegistryDefId = @id)
                     OR RegistryEntryId IN {Entries}) AS HistoryRows
            """,
            new SqlParameter("@id", id)).ToListAsync(ct).ConfigureAwait(false);
#pragma warning restore EF1002

        var r = rows.Single();
        return new RegistryDeletionCounts(
            r.Entries, r.Values, r.EntryKeys, r.EntryLinks, r.Fields, r.KeyDefs, r.Rules, r.Levels, r.ImportProfiles,
            r.RegistryUses, r.Grants, r.Drafts, r.HistoryRows);
    }

    /// <summary>Посилання з таблиць бази: кожен знайдений у каталозі стовпець мінус власні рядки довідника.</summary>
    private async Task<IReadOnlyList<RegistryDeletionBlocker>> ReferencesAsync(
        int id, bool lockForChange, bool retired, CancellationToken ct)
    {
        var columns = await db.Database.SqlQueryRaw<ReferenceColumn>(ReferenceColumnsSql).ToListAsync(ct).ConfigureAwait(false);

        var names = columns.Select(c => c.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = Sentinels.Where(s => !names.Contains(s)).ToList();
        if (missing.Count > 0)
        {
            // ⛔ Fail closed: не видно каталогу (права, інша схема) — це не «посилань немає».
            throw new InvalidOperationException("The database catalog does not show reference columns: " + string.Join(", ", missing));
        }

        // Один стовпець може прийти двічі (ключ + ім'я) з різною ціллю: ціль ключа точніша.
        var distinct = columns
            .GroupBy(c => c.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderBy(c => c.Target == "def" || c.Target == "entry" ? 1 : 0).First())
            .OrderBy(c => c.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var result = new List<RegistryDeletionBlocker>();
        foreach (var column in distinct)
        {
            var target = column.Target switch
            {
                "def" => "r.[{0}] = @id",
                "entry" => "r.[{0}] IN " + Entries,
                "field" => "r.[{0}] IN (SELECT f.Id FROM cfg.RegistryFieldDef AS f WHERE f.RegistryDefId = @id)",
                "key" => "r.[{0}] IN (SELECT k.Id FROM cfg.RegistryKeyDef AS k WHERE k.RegistryDefId = @id)",
                _ => "r.[{0}] IN (SELECT l.Id FROM cfg.RegistryLevelDef AS l WHERE l.RegistryDefId = @id)",
            };
            var predicate = string.Format(CultureInfo.InvariantCulture, target, column.Column.Replace("]", "]]", StringComparison.Ordinal));
            var owned = Owned.TryGetValue(column.Key, out var condition) ? condition : "1 = 0";
            if (retired && string.Equals(column.Key, "cfg.RegistryUse.RegistryDefId", StringComparison.OrdinalIgnoreCase))
            {
                owned = $"({owned}) OR {DeadUse}";
            }

            // ⚠ Таблиці конфігурації — під HOLDLOCK у транзакції видалення: нове посилання (колонка шаблону, ребро,
            // правило) чекає кінця транзакції й бачить, що довідника вже немає. Дані документів і розрахунків
            // (doc/arc/calc) без діапазонних замків (✎ R3 AC-6): серіалізований скан великих таблиць розрахунків
            // (calc.CalculationStep на live ~46 ГБ) ескалював би до табличного S-замка
            // й зупинив би запис розрахунків до коміту. Під RCSI читання тут замків не бере; посилання з FK
            // (MethodologySubstance/Constant) нова вставка під час видалення валить на 547 → 409, відкат.
            var hint = lockForChange && column.Schema is "cfg" or "ext" or "sec"
                ? " WITH (HOLDLOCK)"
                : string.Empty;

            // ⚠ CASE, а не NOT (…): NULL у власній умові дав би UNKNOWN і мовчки сховав би посилання.
#pragma warning disable EF1002 // ⚠ Імена — з каталогу бази (sys.*), не з вводу; значення — параметром.
            var sql = $"SELECT COUNT_BIG(*) AS Value FROM (SELECT TOP ({CountCap.ToString(CultureInfo.InvariantCulture)}) 1 AS x "
                      + $"FROM [{Escape(column.Schema)}].[{Escape(column.Table)}] AS r{hint} "
                      + $"WHERE {predicate} AND CASE WHEN {owned} THEN 1 ELSE 0 END = 0) AS q";
            var count = (await db.Database.SqlQueryRaw<long>(sql, new SqlParameter("@id", id))
                .ToListAsync(ct).ConfigureAwait(false)).Single();
#pragma warning restore EF1002
            if (count > 0)
            {
                result.Add(new RegistryDeletionBlocker(KindOf(column.Schema, column.Table), column.Key, count));
            }
        }

        result.AddRange(await FormulaUsesAsync(id, lockForChange, ct).ConfigureAwait(false));
        return result;
    }

    /// <summary>
    /// fx-registry-use-complete: live template formulas that read the registry, also when their text does not name it. The location is the
    /// one of the text of the formula: <c>RegistryDeletionHandler.Blockers</c> names it once. A formula of a draft or of a version that is
    /// no longer in use does not block here.
    /// </summary>
    private async Task<IReadOnlyList<RegistryDeletionBlocker>> FormulaUsesAsync(int id, bool lockForChange, CancellationToken ct)
    {
        var hint = lockForChange ? " WITH (HOLDLOCK)" : string.Empty;
        var sql = $"SELECT DISTINCT TOP ({CountCap.ToString(CultureInfo.InvariantCulture)}) r.SourceId AS Value FROM cfg.RegistryUse AS r{hint} "
                  + $"WHERE r.RegistryDefId = @id AND r.SourceKind = 0 AND r.SourceId IN ({SourceBindingDropSql.LiveTemplateFormulas})";
#pragma warning disable EF1002 // Constants only; the value is a parameter.
        var formulas = await db.Database.SqlQueryRaw<int>(sql, new SqlParameter("@id", id))
            .ToListAsync(ct).ConfigureAwait(false);
#pragma warning restore EF1002
        return
        [
            .. formulas.Order().Select(f => new RegistryDeletionBlocker(
                KindOf("cfg", "RegistryUse"), "cfg.FormulaDef#" + f.ToString(CultureInfo.InvariantCulture), 1)),
        ];
    }

    /// <summary>Тексти, у яких трапляється код довідника (рішення «називає чи ні» — у застосунку).</summary>
    private async Task<IReadOnlyList<RegistryTextSource>> TextsAsync(int id, string code, bool lockForChange, LiveVersions? live, CancellationToken ct)
    {
        // The search is binary, not by the collation of the column: RegistryMentionSql says why nothing is lost.
        var codePattern = RegistryMentionSql.CodePattern(code);

        // Скрипти методологій (усі версії, включно з чернетками) — компілює застосунок.
        // perf-registry-where-used: of the published ones only those with a saved use of the registry, the others are searched.
        var (recorded, searched) = await ScriptsToReadAsync(id, everyText: lockForChange, ct).ConfigureAwait(false);
        // ⛔ By the ids, not `judged.Contains(v.Id)`: over some tens of ids the server scans all versions, compares every text first and only
        // then looks at the ids, so the texts that the record spares were read as well.
        var judged = new SqlParameter("@judged", System.Data.SqlDbType.NVarChar, -1)
        {
            Value = System.Text.Json.JsonSerializer.Serialize(recorded.Concat(searched)),
        };
        var scripts = await (
                from v in db.MethodologyVersions
                    .FromSqlRaw(
                        "SELECT v.* FROM OPENJSON(@judged) WITH (Id int '$') AS j INNER LOOP JOIN calc.MethodologyVersion AS v ON v.Id = j.Id",
                        judged)
                    .AsNoTracking()
                where recorded.Contains(v.Id)
                      || EF.Functions.Like(EcrDbContext.SqlUpper(EF.Functions.Collate(v.ScriptText!, RegistryMentionSql.Collation)), codePattern)
                join m in db.Methodologies.AsNoTracking() on v.MethodologyId equals m.Id
                orderby m.Code, v.Version
                select new { v.Id, m.Code, v.Version, v.Status, v.ScriptText, v.NumericMode, m.Kind, v.Level })
            .ToListAsync(ct).ConfigureAwait(false);

        var result = scripts
            .Select(s => new RegistryTextSource(
                $"methodology {s.Code} v{s.Version.ToString(CultureInfo.InvariantCulture)} ({s.Status}) script",
                s.ScriptText!,
                IsScript: true,
                s.NumericMode,
                IsLibrary: s.Kind == MethodologyKind.Library,
                IsModuleLevel: s.Level == CalculationLevel.Module,
                Blocks: live is null || live.Methodologies.Contains(s.Id)))
            .ToList();

#pragma warning disable EF1002 // Only constant fragments are interpolated (column names of this file); the values are parameters.
        var rows = await db.Database.SqlQueryRaw<TextRow>($"""
            SELECT N'methodology ' + m.Code + N' v' + CAST(v.Version AS nvarchar(20)) + N'.' + f.Code AS Location, f.Expression AS Text, N'F' AS OwnerKind, v.Id AS OwnerId
              FROM calc.MethodologyFormula AS f
              JOIN calc.MethodologyVersion AS v ON v.Id = f.MethodologyVersionId
              JOIN calc.Methodology AS m ON m.Id = v.MethodologyId
             WHERE {RegistryMentionSql.Names("f.Expression")}
            UNION ALL
            SELECT N'methodology ' + m.Code + N' v' + CAST(v.Version AS nvarchar(20)) + N' category rule', c.Expression, N'M', v.Id
              FROM calc.CategoryRule AS c
              JOIN calc.MethodologyVersion AS v ON v.Id = c.MethodologyVersionId
              JOIN calc.Methodology AS m ON m.Id = v.MethodologyId
             WHERE {RegistryMentionSql.Names("c.Expression")}
            UNION ALL
            SELECT N'methodology ' + m.Code + N' v' + CAST(v.Version AS nvarchar(20)) + N' rule ' + r.Code, r.MatchJson, N'M', v.Id
              FROM calc.MethodologyRule AS r
              JOIN calc.MethodologyVersion AS v ON v.Id = r.MethodologyVersionId
              JOIN calc.Methodology AS m ON m.Id = v.MethodologyId
             WHERE {RegistryMentionSql.Names("r.MatchJson")}
            UNION ALL
            SELECT N'methodology ' + m.Code + N' row activity filter', m.RowActivityFilter, NULL, NULL
              FROM calc.Methodology AS m WHERE {RegistryMentionSql.Names("m.RowActivityFilter")}
            UNION ALL
            SELECT N'cfg.FormulaDef#' + CAST(f.Id AS nvarchar(20)), f.Expression, N'T', f.Id
              FROM cfg.FormulaDef AS f
             WHERE {RegistryMentionSql.Names("f.Expression")}
            UNION ALL
            SELECT N'cfg.ValidationRule#' + CAST(v.Id AS nvarchar(20)), v.Expression, NULL, NULL FROM cfg.ValidationRule AS v WHERE {RegistryMentionSql.Names("v.Expression")}
            UNION ALL
            SELECT N'cfg.PeriodAccessRuleDef#' + CAST(p.Id AS nvarchar(20)), p.ConditionExpr, NULL, NULL FROM cfg.PeriodAccessRuleDef AS p WHERE {RegistryMentionSql.Names("p.ConditionExpr")}
            UNION ALL
            SELECT N'cfg.ColumnDef#' + CAST(c.Id AS nvarchar(20)) + N' lookup filter', c.LookupFilter, NULL, NULL FROM cfg.ColumnDef AS c WHERE {RegistryMentionSql.Names("c.LookupFilter")}
            UNION ALL
            SELECT N'cfg.CalculationBinding#' + CAST(b.Id AS nvarchar(20)), b.MatchJson, NULL, NULL FROM cfg.CalculationBinding AS b WHERE {RegistryMentionSql.Names("b.MatchJson")}
            UNION ALL
            SELECT N'cfg.TableRelationDef#' + CAST(t.Id AS nvarchar(20)), ISNULL(t.MatchJson, N'') + N' ' + ISNULL(t.MapJson, N''), NULL, NULL
              FROM cfg.TableRelationDef AS t WHERE {RegistryMentionSql.Names("ISNULL(t.MatchJson, N'') + N' ' + ISNULL(t.MapJson, N'')")}
            UNION ALL
            SELECT N'registry ' + d.Code + N' rule ' + r.Code, ISNULL(r.Expression, N'') + N' ' + ISNULL(r.ParametersJson, N''), NULL, NULL
              FROM cfg.RegistryRuleDef AS r JOIN cfg.RegistryDef AS d ON d.Id = r.RegistryDefId
             WHERE r.RegistryDefId <> @registry AND {RegistryMentionSql.Names("ISNULL(r.Expression, N'') + N' ' + ISNULL(r.ParametersJson, N'')")}
            UNION ALL
            SELECT N'registry ' + d.Code + N' definition draft', x.ContentJson, NULL, NULL
              FROM cfg.RegistryDefinitionDraft AS x JOIN cfg.RegistryDef AS d ON d.Id = x.RegistryDefId
             WHERE x.RegistryDefId <> @registry AND {RegistryMentionSql.Names("x.ContentJson")}
            UNION ALL
            SELECT N'registry ' + d.Code + N' import profile ' + p.Code, p.SpecJson, NULL, NULL
              FROM cfg.RegistryImportProfile AS p JOIN cfg.RegistryDef AS d ON d.Id = p.RegistryDefId
             WHERE p.RegistryDefId <> @registry AND {RegistryMentionSql.Names("p.SpecJson")}
            UNION ALL
            SELECT N'permit type ' + t.Code + N' draft', t.DraftJson, NULL, NULL FROM cfg.PermitTypeDef AS t
             WHERE {RegistryMentionSql.Names("t.DraftJson")}
            UNION ALL
            SELECT N'sec.RoleAssignment#' + CAST(a.Id AS nvarchar(20)) + N' scope', a.ScopeJson, NULL, NULL FROM sec.RoleAssignment AS a
             WHERE {RegistryMentionSql.Names("a.ScopeJson")}
            UNION ALL
            -- ✎ R3 №3: налаштування системи (напр. AirLimits `Default*Registry`), аргументи формул, тест-кейси методологій,
            -- значення рядків за замовчуванням, фільтри залежностей формул, зовнішні налаштування проєкту.
            SELECT N'sys_ecr.SystemSetting ' + s.[Key], s.[Value], NULL, NULL FROM sys_ecr.SystemSetting AS s
             WHERE {RegistryMentionSql.Names("s.[Value]")}
            UNION ALL
            SELECT N'methodology ' + m.Code + N' v' + CAST(v.Version AS nvarchar(20)) + N'.' + f.Code + N' arguments', f.ArgumentsCsv, N'F', v.Id
              FROM calc.MethodologyFormula AS f
              JOIN calc.MethodologyVersion AS v ON v.Id = f.MethodologyVersionId
              JOIN calc.Methodology AS m ON m.Id = v.MethodologyId
             WHERE {RegistryMentionSql.Names("f.ArgumentsCsv")}
            UNION ALL
            SELECT N'methodology ' + m.Code + N' v' + CAST(v.Version AS nvarchar(20)) + N' test case ' + c.Code,
                   ISNULL(c.InputJson, N'') + N' ' + ISNULL(c.ExpectedJson, N''), N'M', v.Id
              FROM calc.TestCase AS c
              JOIN calc.MethodologyVersion AS v ON v.Id = c.MethodologyVersionId
              JOIN calc.Methodology AS m ON m.Id = v.MethodologyId
             WHERE {RegistryMentionSql.Names("ISNULL(c.InputJson, N'') + N' ' + ISNULL(c.ExpectedJson, N'')")}
            UNION ALL
            SELECT N'cfg.RowDef#' + CAST(r.Id AS nvarchar(20)) + N' cell defaults', r.CellDefaultsJson, NULL, NULL FROM cfg.RowDef AS r
             WHERE {RegistryMentionSql.Names("r.CellDefaultsJson")}
            UNION ALL
            SELECT N'cfg.FormulaDependency#' + CAST(d.Id AS nvarchar(20)) + N' filter', d.FilterJson,
                   CASE WHEN f.Id IS NULL THEN NULL ELSE N'T' END, f.Id
              FROM cfg.FormulaDependency AS d
              LEFT JOIN cfg.FormulaDef AS f ON f.Id = d.FormulaDefId
             WHERE {RegistryMentionSql.Names("d.FilterJson")}
            UNION ALL
            SELECT N'project ' + p.Code + N' external settings', p.ExternalSettingsJson, NULL, NULL FROM doc.Project AS p
             WHERE {RegistryMentionSql.Names("p.ExternalSettingsJson")}
            """,
            RegistryMentionSql.Parameters(id, codePattern)).ToListAsync(ct).ConfigureAwait(false);
#pragma warning restore EF1002

        result.AddRange(rows
            .Where(r => r.Text is not null)
            .Select(r => new RegistryTextSource(
                r.Location,
                r.Text!,
                IsScript: false,
                Blocks: live is null || r.OwnerId is not { } owner || live.Executes(r.OwnerKind, owner))));
        return result;
    }

    /// <summary>
    /// perf-registry-where-used: the versions whose script may name the registry. <c>Recorded</c>: the uses of the version are known to be
    /// complete and this registry is among them. <c>Searched</c>: there is no such record, only the text can tell.
    /// </summary>
    /// <remarks>
    /// ⛔ In doubt the text is searched: a use that nobody sees lets the registry be deleted. The record of a published script is complete when
    /// its publication wrote it (<c>MethodologyRegistryUseBuilder</c>, and <see cref="RegistryArrivalUses"/> for a registry that came later) or
    /// <see cref="RegistryUseCompletionBackfill"/> has read it. Not complete: a draft; the script left in a version that calculates by formulas
    /// (its record is the one of the formulas); a version the completion could not read; every version while the completion has not finished.
    /// The deletion itself (<paramref name="everyText"/>) searches every text: it cannot be undone, and a script published while the registry
    /// was being created has no record.
    /// </remarks>
    private async Task<(List<int> Recorded, List<int> Searched)> ScriptsToReadAsync(int id, bool everyText, CancellationToken ct)
    {
        var state = await RegistryUseCompletionState.ReadAsync(db, RegistryUseCompletionState.Key, ct).ConfigureAwait(false);
        var complete = !everyText && state is { Done: true, Revision: RegistryUseCompletionBackfill.CurrentRevision };
        HashSet<int> unread = state is null
            ? []
            : [.. state.Methodologies.Failed, .. state.Methodologies.GivenUp.Keys, .. state.Libraries.Failed, .. state.Libraries.GivenUp.Keys];
        var versions = await db.MethodologyVersions.AsNoTracking()
            .Where(v => v.ScriptText != null)
            .Select(v => new
            {
                v.Id,
                Published = v.Engine == MethodologyEngine.Script
                            && (v.Status == TemplateVersionStatus.Published || v.Status == TemplateVersionStatus.Deprecated),
                Uses = db.RegistryUses.Any(u => u.SourceKind == RegistryUse.MethodologyVersionSource && u.SourceId == v.Id && u.RegistryDefId == id),
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var recorded = versions.ToLookup(v => complete && v.Published && !unread.Contains(v.Id));
        return ([.. recorded[true].Where(v => v.Uses).Select(v => v.Id)], [.. recorded[false].Select(v => v.Id)]);
    }

    private static string KindOf(string schema, string table) => (schema + "." + table).ToUpperInvariant() switch
    {
        "CFG.COLUMNDEF" => "templateColumn",
        "CFG.HEADERFIELDDEF" => "headerField",
        "CFG.REGISTRYFIELDDEF" => "registryField",
        "CFG.REGISTRYUSE" => "registryUse",
        "DIC.REGISTRYEXTERNALKEY" => "externalKey",
        "EXT.SOURCEENTITY" or "EXT.ENTITYFIELDMAP" or "EXT.SOURCEEVENTVALUEMAP" => "externalSource",
        "CFG.PERMITGROUP" or "CFG.PERMITTYPEDEF" or "CFG.PERMITTYPETABLE" or "CFG.PERMITFIELDMETA" => "permit",
        "CALC.METHODOLOGYSUBSTANCE" or "CALC.METHODOLOGYCONSTANT" => "methodology",
        "CALC.CALCULATIONRESULT" or "CALC.CALCULATIONSTEP" => "documentData", // R3 №2: результати й траса розрахунків
        _ when schema is "doc" or "arc" => "documentData",
        _ when schema is "dic" => "registryLink",
        _ => "foreignKey",
    };

    private static string Escape(string name) => name.Replace("]", "]]", StringComparison.Ordinal);

    private sealed class ReferenceColumn
    {
        public string Schema { get; set; } = null!;
        public string Table { get; set; } = null!;
        public string Column { get; set; } = null!;
        public string Target { get; set; } = null!;
        public string Key => Schema + "." + Table + "." + Column;
    }

    private sealed class TextRow
    {
        public string Location { get; set; } = null!;
        public string? Text { get; set; }
        public string? OwnerKind { get; set; }
        public int? OwnerId { get; set; }
    }

    private sealed class CountsRow
    {
        public long Entries { get; set; }
        public long Values { get; set; }
        public long EntryKeys { get; set; }
        public long EntryLinks { get; set; }
        public long Fields { get; set; }
        public long KeyDefs { get; set; }
        public long Rules { get; set; }
        public long Levels { get; set; }
        public long ImportProfiles { get; set; }
        public long RegistryUses { get; set; }
        public long Grants { get; set; }
        public long Drafts { get; set; }
        public long HistoryRows { get; set; }
    }
}
