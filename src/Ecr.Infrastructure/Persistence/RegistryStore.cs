using System.Globalization;
using Ecr.Application.Calculations.RegistryReads;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Retirement;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="IRegistryStore"/> над <see cref="EcrDbContext"/>.</summary>
public sealed class RegistryStore(EcrDbContext db, IClock? clock = null) : IRegistryStore
{
    /// <summary>Скільки кодів чи ідентифікаторів іде в один пакетний запит.</summary>
    private const int LookupChunkSize = 1000;

    /// <summary>
    /// Мітка SQL-запиту «чи є комірки з посиланням на довідник» (<c>R-05</c>).
    /// </summary>
    /// <remarks>
    /// Коментар у тексті запиту: за ним тест знаходить план у кеші й перевіряє,
    /// що комірки читаються індексом, а не сканом.
    /// </remarks>
    public const string WhereUsedCellsTag = "R-05 registry where-used: cells";

    /// <inheritdoc />
    public Task<RegistryDef?> FindDefinitionAsync(string code, CancellationToken ct)
        => db.RegistryDefs
             .Include(d => d.Fields)
             .FirstOrDefaultAsync(d => d.Code == code, ct);

    /// <inheritdoc />
    public Task<RegistryDef?> FindDefinitionByIdAsync(int registryDefId, CancellationToken ct)
        => db.RegistryDefs
             .Include(d => d.Fields)
             .FirstOrDefaultAsync(d => d.Id == registryDefId, ct);

    /// <inheritdoc />
    public async Task<bool> LockDefinitionIsStaleAsync(int registryDefId, int loadedVersion, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "The registry definition lock is taken only inside a transaction: outside one it would be released immediately.");
        }

        var current = await db.Database
            .SqlQuery<int>($"SELECT DefinitionVersion AS Value FROM cfg.RegistryDef WITH (UPDLOCK, HOLDLOCK) WHERE Id = {registryDefId}")
            .OrderBy(v => v)
            .Take(1)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return current.Count == 0 || current[0] != loadedVersion;
    }

    /// <inheritdoc />
    public Task<bool> IsArchivedNowAsync(int registryDefId, CancellationToken ct)
        => db.RegistryDefs.AnyAsync(r => r.Id == registryDefId && !r.IsActive, ct);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Власник — транзакція (<c>@LockOwner = 'Transaction'</c>): замок знімає коміт чи відкат; поза транзакцією
    /// <c>sp_getapplock</c> відмовляє, тож тут — явна відмова. Не дочекалися (<c>&lt; 0</c>) — та сама відмова 409
    /// <c>lockTimeout</c>, що й на будь-якому вичерпаному очікуванні блокування: нічого не збережено, дію можна повторити.
    /// </remarks>
    public async Task LockProvisioningAsync(string resource, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(resource);
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "The provisioning lock is taken only inside a transaction: outside one it would be released immediately.");
        }

        var result = new Microsoft.Data.SqlClient.SqlParameter("@rc", System.Data.SqlDbType.Int)
        {
            Direction = System.Data.ParameterDirection.Output,
        };

        await db.Database.ExecuteSqlRawAsync(
            "EXEC @rc = sp_getapplock @Resource = @res, @LockMode = N'Exclusive', "
            + "@LockOwner = N'Transaction', @LockTimeout = @timeout;",
            [
                result,
                new Microsoft.Data.SqlClient.SqlParameter("@res", "ecr.provision." + resource.ToUpperInvariant()),
                new Microsoft.Data.SqlClient.SqlParameter("@timeout", LockWaitGuard.LockTimeoutMs),
            ],
            ct).ConfigureAwait(false);

        if (result.Value is not int rc || rc < 0)
        {
            throw new Application.Errors.ConcurrencyConflictException(
                Domain.Errors.ErrorCodes.SheetBusy,
                "Те саме розгортання саме виконує інший запит чи вузол. Нічого не збережено; повторіть дію за мить.",
                new Dictionary<string, object?> { ["messageKey"] = LockWaitGuard.MessageKey });
        }
    }

    /// <inheritdoc />
    public async Task<int?> FindFieldHoldingReferenceAsync(IReadOnlyCollection<int> registryFieldDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registryFieldDefIds);

        if (registryFieldDefIds.Count == 0)
        {
            return null;
        }

        var fieldIds = registryFieldDefIds.ToList();
        var inTransaction = db.Database.CurrentTransaction is not null;
        if (inTransaction)
        {
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;", ct).ConfigureAwait(false);
        }

        // `FirstOrDefault` по проєкції без `Take`-стелі: SQL Server зупиняється на першому рядку
        // (`TOP 1`), тобто це і є EXISTS; значення видалених записів теж враховуються.
        var holder = await db.RegistryValues
            .AsNoTracking()
            .Where(v => v.ValueRefEntryId != null && fieldIds.Contains(v.RegistryFieldDefId))
            .Select(v => (int?)v.RegistryFieldDefId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (inTransaction)
        {
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION ISOLATION LEVEL READ COMMITTED;", ct).ConfigureAwait(false);
        }

        return holder;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ БЕЗ <c>AsNoTracking</c> навмисно (поза задачею перерахунку, див. нижче) — дзеркально до
    /// <see cref="FindDefinitionAsync"/>, який цей метод і замінює в циклі.
    /// Єдиний споживач змінює знайдене (<c>SwitchSource</c>) і зберігає;
    /// невідстежуваний результат зробив би перемикання порожньою операцією.
    /// </remarks>
    public async Task<IReadOnlyList<RegistryDef>> FindDefinitionsAsync(
        IReadOnlyCollection<string> codes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(codes);

        if (codes.Count == 0)
        {
            return [];
        }

        // Матеріалізуємо набір у список: EF перекладає `Contains` по списку в
        // `IN (…)`, і колація порівняння лишається тією самою, що й у
        // `FindDefinitionAsync` (`d.Code == code`) — тобто регістронезалежною.
        var wanted = codes.ToList();

        // ✎ CALC-ENGINE-PERF 18.12 (крок 6): у задачі перерахунку (кеш задачі відкрито) описи лише читаються — без
        // відстеження (перемикання джерела, якому потрібне відстеження, у задачі перерахунку не буває); поза нею — як було.
        var source = Application.Ports.CalculationJobCache.Current is null ? db.RegistryDefs : db.RegistryDefs.AsNoTracking();
        return await source
                       .Include(d => d.Fields)
                       .Where(d => wanted.Contains(d.Code))
                       .OrderBy(d => d.Code)
                       .ToListAsync(ct)
                       .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RegistryDef>> ListDefinitionsAsync(CancellationToken ct)
        => await db.RegistryDefs
                   .AsNoTracking()
                   .Include(d => d.Fields)
                   .Where(d => d.IsActive)
                   .OrderBy(d => d.Code)
                   .ToListAsync(ct)
                   .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, int>> CountCurrentEntriesAsync(DateOnly asOf, CancellationToken ct)
    {
        // Проєкція п'яти полів по активних не видалених записах; вікно чинності рахує
        // RegistryEntryStanding.IsValidOn — те саме, що й пікер, а не друга умова в SQL.
        var rows = await db.RegistryEntries
            .AsNoTracking()
            .Where(e => e.IsActive && !e.IsDeleted)
            .Select(e => new RegistryEntryStanding(e.Id, e.RegistryDefId, e.IsActive, e.IsDeleted, e.ValidFrom, e.ValidTo))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows
            .Where(r => r.IsValidOn(asOf))
            .GroupBy(r => r.RegistryDefId)
            .ToDictionary(g => g.Key, g => g.Count());
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, RegistryTemplateUsage>> CountTemplateUsageAsync(CancellationToken ct)
    {
        var groups = await (
            from column in db.ColumnDefs.AsNoTracking()
            where column.LookupRegistryDefId != null && !column.IsDeleted
            join table in db.TableDefs.AsNoTracking() on column.TableDefId equals table.Id
            join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
            where !table.IsDeleted && !sheet.IsDeleted
            join version in db.TemplateVersions.AsNoTracking() on sheet.TemplateVersionId equals version.Id
            group column by new { RegistryDefId = column.LookupRegistryDefId!.Value, version.TemplateId } into g
            select new { g.Key.RegistryDefId, g.Key.TemplateId, Columns = g.Count() })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Поля шапки (Lookup) теж посилаються на довідник/групу (FK Restrict): без них група, використана лише шапкою,
        // виглядала б невикористаною, а видалення давало 500 замість 409 (F13 P2-1).
        var headers = await (
            from field in db.HeaderFieldDefs.AsNoTracking()
            where field.LookupRegistryDefId != null && !field.IsDeleted
            join version in db.TemplateVersions.AsNoTracking() on field.TemplateVersionId equals version.Id
            group field by new { RegistryDefId = field.LookupRegistryDefId!.Value, version.TemplateId } into g
            select new { g.Key.RegistryDefId, g.Key.TemplateId, Columns = g.Count() })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return groups
            .Concat(headers)
            .GroupBy(g => (g.RegistryDefId, g.TemplateId))
            .Select(g => new { g.Key.RegistryDefId, g.Key.TemplateId, Columns = g.Sum(x => x.Columns) })
            .GroupBy(g => g.RegistryDefId)
            .ToDictionary(g => g.Key, g => new RegistryTemplateUsage(g.Sum(x => x.Columns), g.Count()));
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<int>> ListDefinitionIdsWithDraftAsync(CancellationToken ct)
        => (await db.RegistryDefs
            .AsNoTracking()
            .Where(d => db.RegistryDefinitionDrafts.Any(draft => draft.RegistryDefId == d.Id))
            .Select(d => d.Id)
            .OrderBy(id => id)
            .ToListAsync(ct)
            .ConfigureAwait(false)).ToHashSet();

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, string>> GetUserDisplayNamesAsync(
        IReadOnlyCollection<int> userIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(userIds);

        if (userIds.Count == 0)
        {
            return new Dictionary<int, string>();
        }

        var ids = userIds as int[] ?? [.. userIds];

        return await db.Users
            .AsNoTracking()
            .Where(u => ids.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void AddDefinition(RegistryDef definition) => db.RegistryDefs.Add(definition);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Темпорального фільтра тут немає навмисно: чинність рахує
    /// <c>RegistryResolver</c>. Продублювати умову в SQL означало б мати два
    /// визначення «чинний», які розійдуться на межах вікна першої ж правки.
    /// </remarks>
    // ⛔ No limit: an entry left out is a value a calculation, a list of choices or a permit does not find.
    public async Task<IReadOnlyList<RegistryEntry>> ListEntriesAsync(
        int registryDefId, CancellationToken ct)
        => await db.RegistryEntries
                   .AsNoTracking()
                   .Where(e => e.RegistryDefId == registryDefId)
                   .OrderBy(e => e.Ordinal)
                   .ThenBy(e => e.Code)
                   .ToListAsync(ct)
                   .ConfigureAwait(false);

    /// <inheritdoc />
    public Task<RegistryEntry?> FindEntryAsync(long registryEntryId, CancellationToken ct)
        => db.RegistryEntries.FirstOrDefaultAsync(e => e.Id == registryEntryId, ct);

    /// <inheritdoc />
    public async Task<IReadOnlySet<long>> FindExistingEntryIdsAsync(
        IReadOnlyCollection<long> registryEntryIds, CancellationToken ct)
    {
        if (registryEntryIds.Count == 0)
        {
            return new HashSet<long>();
        }

        var found = await db.RegistryEntries
            .Where(e => registryEntryIds.Contains(e.Id))
            .Select(e => e.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return found.ToHashSet();
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Проєкція, а не сутності: шлях запису комірок не змінює записів
    /// довідника, і тягнути назви (<c>DisplayL10n</c>) заради п'яти полів
    /// немає сенсу. Темпорального фільтра в SQL немає навмисно — чинність
    /// рахує <see cref="RegistryEntryStanding.IsValidOn"/> тим самим вікном,
    /// що й пікер.
    /// </remarks>
    public async Task<IReadOnlyList<RegistryEntryStanding>> FindEntryStandingsAsync(
        IReadOnlyCollection<long> registryEntryIds, CancellationToken ct)
    {
        if (registryEntryIds.Count == 0)
        {
            return [];
        }

        return await db.RegistryEntries
            .AsNoTracking()
            .Where(e => registryEntryIds.Contains(e.Id))
            .Select(e => new RegistryEntryStanding(
                e.Id, e.RegistryDefId, e.IsActive, e.IsDeleted, e.ValidFrom, e.ValidTo,
                e.LevelId == null
                    ? null
                    : db.RegistryLevelDefs.Where(l => l.Id == e.LevelId).Select(l => l.Code).FirstOrDefault()))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<RegistryEntry?> FindEntryByCodeAsync(
        int registryDefId, string code, CancellationToken ct)
        => db.RegistryEntries
             .TagWith(RegistryReadTags.EntryCodes)
             .FirstOrDefaultAsync(e => e.RegistryDefId == registryDefId && e.Code == code, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<RegistryEntryLink>> ListInboundLinksAsync(
        int registryDefId, CancellationToken ct)
    {
        // Зв'язки, у яких ПРАВОРУЧ стоїть запис цього довідника: саме вони
        // звужують його список обраним записом іншого довідника (ФВ-8.4).
        var query =
            from link in db.RegistryEntryLinks.AsNoTracking()
            join right in db.RegistryEntries.AsNoTracking()
                on link.RightEntryId equals right.Id
            where right.RegistryDefId == registryDefId
            orderby link.Id
            select link;

        return await query.ToListAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Рахуються комірки, а не рядки: питання «чи можна видалити» ставиться до
    /// посилань, і рядок із двома комірками на той самий запис — два посилання.
    /// Точне число потрапляє в текст помилки, тому воно має бути чесним.
    ///
    /// ⛔ <c>PeriodKey</c> сюди НЕ додається, хоча <c>doc.CellValue</c>
    /// партиціонована, і директива №14 (<c>WR-05</c>) називає цей рядок серед
    /// кандидатів. Запит глобальний ЗА ЗМІСТОМ: питання не «чи посилається на
    /// запис цей період», а «чи посилається на нього хоч хтось у системі». З
    /// ключем партиції видалення запису довідника перестало б бачити посилання
    /// з інших періодів — тобто прискорення обернулося б тихою втратою даних,
    /// а не оптимізацією. Ціна чесної відповіді тут — повний прохід по
    /// партиціях, і він виправданий: викликач один
    /// (<c>RegistryAdminHandlers</c>, видалення запису), і це не гарячий шлях.
    /// <para>
    /// ⛔ V-08: решта видів рахується тут само, одним викликом. Посилання з
    /// записів, які самі видалені логічно, не блокують: такий запис поза обігом
    /// і сам нічого не показує.
    /// </para>
    /// </remarks>
    public async Task<RegistryEntryReferences> CountReferencesAsync(long registryEntryId, CancellationToken ct)
    {
        var cells = await db.CellValues
            .CountAsync(c => c.ValueRegistryEntryId == registryEntryId, ct).ConfigureAwait(false);

        var headers = await db.DocumentHeaderValues
            .CountAsync(h => h.ValueRegistryEntryId == registryEntryId, ct).ConfigureAwait(false);

        var values = await (
                from value in db.RegistryValues.AsNoTracking()
                join owner in db.RegistryEntries.AsNoTracking() on value.RegistryEntryId equals owner.Id
                where value.ValueRefEntryId == registryEntryId
                      && owner.Id != registryEntryId
                      && !owner.IsDeleted
                select value.Id)
            .CountAsync(ct).ConfigureAwait(false);

        var children = await db.RegistryEntries
            .CountAsync(e => e.ParentEntryId == registryEntryId && !e.IsDeleted, ct).ConfigureAwait(false);

        var links = await db.RegistryEntryLinks
            .CountAsync(l => l.LeftEntryId == registryEntryId || l.RightEntryId == registryEntryId, ct)
            .ConfigureAwait(false);

        var constants = await db.MethodologyConstants
            .CountAsync(c => c.SubstanceEntryId == registryEntryId, ct).ConfigureAwait(false);

        var substances = await db.MethodologySubstances
            .CountAsync(m => m.SubstanceEntryId == registryEntryId, ct).ConfigureAwait(false);

        // ⛔ C-13: історія дозволів (j) тримає запис так само, як комірка (див. purge у FindHardReferencesAsync).
        cells += await db.PermitSegments.CountAsync(s => s.RegistryEntryId == registryEntryId, ct).ConfigureAwait(false)
                 + await db.CellPermitParts.CountAsync(p => p.RegistryEntryId == registryEntryId, ct).ConfigureAwait(false)
                 + (await ArchivedEntryUsage.CountAsync(db, [registryEntryId], ct).ConfigureAwait(false)).Sum(e => e.Places);

        return new RegistryEntryReferences(cells, headers, values, children, links, constants, substances);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Ті самі сім видів, що в <see cref="CountReferencesAsync"/>, але власником посилання, який
    /// сам у наборі, нехтується: набір видаляється разом (RT-12, каскад композиції). Набір —
    /// одиниці-сотні записів (кейс і його склад), тому <c>IN (…)</c> одним списком.
    /// </remarks>
    public async Task<RegistryEntryReferences> CountReferencesFromOutsideAsync(
        IReadOnlyCollection<long> registryEntryIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registryEntryIds);

        // The sum of the answers by entry: one set of rules says what a reference from outside is.
        return (await CountReferencesByEntryAsync(registryEntryIds, ct).ConfigureAwait(false)).Values
            .Aggregate(RegistryEntryReferences.None, (sum, one) => sum.Plus(one));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<long, RegistryEntryReferences>> CountReferencesByEntryAsync(
        IReadOnlyCollection<long> registryEntryIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registryEntryIds);

        var found = new Dictionary<long, RegistryEntryReferences>();
        if (registryEntryIds.Count == 0)
        {
            return found;
        }

        var ids = registryEntryIds.Distinct().ToList();

        async Task AddAsync(IQueryable<long> referred, Func<int, RegistryEntryReferences> kind)
        {
            foreach (var one in await referred.GroupBy(id => id).Select(g => new { g.Key, Count = g.Count() })
                         .ToListAsync(ct).ConfigureAwait(false))
            {
                found[one.Key] = found.GetValueOrDefault(one.Key, RegistryEntryReferences.None).Plus(kind(one.Count));
            }
        }

        var none = RegistryEntryReferences.None;
        await AddAsync(
            db.CellValues.Where(c => c.ValueRegistryEntryId != null && ids.Contains(c.ValueRegistryEntryId.Value))
                .Select(c => c.ValueRegistryEntryId!.Value),
            n => none with { Cells = n }).ConfigureAwait(false);
        await AddAsync(
            db.DocumentHeaderValues.Where(h => h.ValueRegistryEntryId != null && ids.Contains(h.ValueRegistryEntryId.Value))
                .Select(h => h.ValueRegistryEntryId!.Value),
            n => none with { HeaderValues = n }).ConfigureAwait(false);

        // ⛔ Саме тут частини композиції перестають блокувати видалення батька: їхнє значення
        // поля композиції посилається на батька, але власник значення — у наборі.
        await AddAsync(
            from value in db.RegistryValues.AsNoTracking()
            join owner in db.RegistryEntries.AsNoTracking() on value.RegistryEntryId equals owner.Id
            where value.ValueRefEntryId != null
                  && ids.Contains(value.ValueRefEntryId.Value)
                  && !ids.Contains(owner.Id)
                  && !owner.IsDeleted
            select value.ValueRefEntryId!.Value,
            n => none with { RegistryValues = n }).ConfigureAwait(false);
        await AddAsync(
            db.RegistryEntries
                .Where(e => e.ParentEntryId != null && ids.Contains(e.ParentEntryId.Value) && !ids.Contains(e.Id) && !e.IsDeleted)
                .Select(e => e.ParentEntryId!.Value),
            n => none with { ChildEntries = n }).ConfigureAwait(false);

        // A link inside the set goes with it. One end in the set: the link counts for that end.
        await AddAsync(
            db.RegistryEntryLinks.Where(l => ids.Contains(l.LeftEntryId) && !ids.Contains(l.RightEntryId)).Select(l => l.LeftEntryId)
                .Concat(db.RegistryEntryLinks.Where(l => ids.Contains(l.RightEntryId) && !ids.Contains(l.LeftEntryId)).Select(l => l.RightEntryId)),
            n => none with { Links = n }).ConfigureAwait(false);
        await AddAsync(
            db.MethodologyConstants.Where(c => c.SubstanceEntryId != null && ids.Contains(c.SubstanceEntryId.Value))
                .Select(c => c.SubstanceEntryId!.Value),
            n => none with { MethodologyConstants = n }).ConfigureAwait(false);
        await AddAsync(
            db.MethodologySubstances.Where(m => ids.Contains(m.SubstanceEntryId)).Select(m => m.SubstanceEntryId),
            n => none with { MethodologySubstances = n }).ConfigureAwait(false);

        // ⛔ C-13: історія дозволів (j) — як комірки (сегменти й частини документа набору не належать).
        foreach (var one in await PermitHistoryUsage.CountSegmentsAsync(db, ids, ct).ConfigureAwait(false))
        {
            found[one.EntryId] = found.GetValueOrDefault(one.EntryId, none).Plus(none with { Cells = one.Places });
        }

        await AddAsync(
            db.CellPermitParts.Where(p => ids.Contains(p.RegistryEntryId)).Select(p => p.RegistryEntryId),
            n => none with { Cells = n }).ConfigureAwait(false);
        foreach (var one in await ArchivedEntryUsage.CountAsync(db, ids, ct).ConfigureAwait(false))
        {
            found[one.EntryId] = found.GetValueOrDefault(one.EntryId, none).Plus(none with { Cells = one.Places });
        }

        return found;
    }

    /// <summary>Мітка запиту «комірки з id запису» перед purge — за нею тест знаходить план у кеші (seek, не скан).</summary>
    public const string HardReferenceCellsTag = "NAE purge where-used: cells";

    /// <summary>Мітка запиту «діти запису в будь-якому стані» перед purge.</summary>
    public const string HardReferenceChildrenTag = "NAE purge where-used: children";

    /// <summary>Стеля підрахунку одного виду: для відмови досить «щонайменше N», повний підрахунок мільйонів комірок — зайвий.</summary>
    public const int HardReferenceCap = 1000;

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Кожен вид — окремий запит зі стелею <see cref="HardReferenceCap"/>. Вартість:
    /// комірки — seek по фільтрованому <c>IX_CellValue_RegistryEntry</c>; діти — seek по <c>IX_RegistryEntry_Parent</c>
    /// (<c>RegistryDefId, ParentEntryId</c>; дитина завжди в тому ж довіднику — інше ловить FK); зв'язки зліва — seek по
    /// <c>UQ_RegistryEntryLink</c>. ⚠ <c>dic.RegistryValue.ValueRefEntryId</c>, праву сторону зв'язку, шапку, константи й мапи
    /// подій індекс не покриває — скан цих таблиць (так само платить і сам FK на DELETE); індекс на
    /// <c>ValueRefEntryId</c> — окрема міграція.
    /// </para>
    /// <para>
    /// Зрізи подання й архів комірок звужені КОНФІГУРАЦІЄЮ: читаються лише версії шаблону / колонки, де поле шапки чи
    /// колонка дивляться на довідник запису (<c>LookupRegistryDefId</c>; опублікована версія незмінна); довідник, якого
    /// немає в жодному шаблоні (дерево НАЕ), не читає їх зовсім.
    /// Зрізи — ще й лише подані після створення запису (раніше id у них бути не могло), і лише версій шаблону з такою
    /// колонкою/полем; у JSON шукається точний токен <c>"value":"id","type":"ref"</c> (<c>SubmissionPayload</c>).
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyDictionary<string, int>> FindHardReferencesAsync(RegistryEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var id = entry.Id;
        var registryDefId = entry.RegistryDefId;
        var kinds = new Dictionary<string, int>(StringComparer.Ordinal);

        void Add(string kind, int n)
        {
            if (n > 0)
            {
                kinds[kind] = kinds.GetValueOrDefault(kind) + n;
            }
        }

        async Task AddAsync(string kind, Task<int> count) => Add(kind, await count.ConfigureAwait(false));

        // ⚠ Запити — послідовно: один DbContext не виконує два запити одночасно.
        await AddAsync(
            RegistryEntryHardReferences.Cells,
            db.CellValues.AsNoTracking().TagWith(HardReferenceCellsTag)
                .Where(c => c.ValueRegistryEntryId != null && c.ValueRegistryEntryId == id)
                .OrderBy(c => c.ValueRegistryEntryId)
                .Take(HardReferenceCap).CountAsync(ct)).ConfigureAwait(false);

        // Feature (j): permit history segments and month parts hold the entry too (FK_PermitSegment_Entry,
        // FK_CellPermitPart_Entry) — a document's use, counted with the cells.
        await AddAsync(
            RegistryEntryHardReferences.Cells,
            db.PermitSegments.AsNoTracking()
                .Where(s => s.RegistryEntryId == id)
                .OrderBy(s => s.Id)
                .Take(HardReferenceCap).CountAsync(ct)).ConfigureAwait(false);
        await AddAsync(
            RegistryEntryHardReferences.Cells,
            db.CellPermitParts.AsNoTracking()
                .Where(p => p.RegistryEntryId == id)
                .OrderBy(p => p.Id)
                .Take(HardReferenceCap).CountAsync(ct)).ConfigureAwait(false);

        // ⚠ OrderBy у кожного запиту зі стелею — за колонкою рівності (порядок індексу, сортування немає): EF без нього
        // попереджає про Take без порядку (EfWarningGuard у тестах).

        // Будь-який власник, крім самого запису (його значення purge видаляє), — і видалений логічно теж: FK тримає рядок.
        await AddAsync(
            RegistryEntryHardReferences.RegistryValues,
            db.RegistryValues.AsNoTracking()
                .Where(v => v.ValueRefEntryId != null && v.ValueRefEntryId == id && v.RegistryEntryId != id)
                .OrderBy(v => v.Id)
                .Take(HardReferenceCap).CountAsync(ct)).ConfigureAwait(false);

        // Діти в будь-якому стані: закриті й видалені логічно теж тримають FK_RegEntry_Parent.
        await AddAsync(
            RegistryEntryHardReferences.ChildEntries,
            db.RegistryEntries.AsNoTracking().TagWith(HardReferenceChildrenTag)
                .Where(e => e.RegistryDefId == registryDefId && e.ParentEntryId != null && e.ParentEntryId == id)
                .OrderBy(e => e.ParentEntryId)
                .Take(HardReferenceCap).CountAsync(ct)).ConfigureAwait(false);

        await AddAsync(
            RegistryEntryHardReferences.Links,
            db.RegistryEntryLinks.AsNoTracking()
                .Where(l => l.LeftEntryId == id || l.RightEntryId == id)
                .OrderBy(l => l.Id)
                .Take(HardReferenceCap).CountAsync(ct)).ConfigureAwait(false);

        await AddAsync(
            RegistryEntryHardReferences.MethodologyConstants,
            db.MethodologyConstants.AsNoTracking()
                .Where(c => c.SubstanceEntryId != null && c.SubstanceEntryId == id)
                .OrderBy(c => c.Id)
                .Take(HardReferenceCap).CountAsync(ct)).ConfigureAwait(false);

        await AddAsync(
            RegistryEntryHardReferences.MethodologySubstances,
            db.MethodologySubstances.AsNoTracking()
                .Where(m => m.SubstanceEntryId == id)
                .OrderBy(m => m.Id)
                .Take(HardReferenceCap).CountAsync(ct)).ConfigureAwait(false);

        await AddAsync(
            RegistryEntryHardReferences.SourceEventValueMaps,
            db.SourceEventValueMaps.AsNoTracking()
                .Where(m => m.RegistryEntryId == id)
                .OrderBy(m => m.Id)
                .Take(HardReferenceCap).CountAsync(ct)).ConfigureAwait(false);

        // Each of the three has the id at most once at a time; the past of a composition is what an approved month reads.
        await AddAsync(
            RegistryEntryHardReferences.GasComposition,
            db.GasCompositionValues.TemporalAll().AsNoTracking()
                .Where(v => v.ComponentEntryId == id)
                .OrderBy(v => v.ComponentEntryId)
                .Take(HardReferenceCap).CountAsync(ct)).ConfigureAwait(false);
        await AddAsync(RegistryEntryHardReferences.GasComposition, db.GasStreams.AsNoTracking().CountAsync(s => s.Id == id, ct)).ConfigureAwait(false);
        await AddAsync(RegistryEntryHardReferences.GasComposition, db.GasCompositionVersions.AsNoTracking().CountAsync(v => v.Id == id, ct)).ConfigureAwait(false);

        // The rules of today, of the approved months and of the archived years: no foreign key, the entry is a text in them.
        var rules = await MatchRuleEntryUsage.CountAsync(db, id, HardReferenceCap, ct).ConfigureAwait(false);
        Add(RegistryEntryHardReferences.MatchRules, rules.Live);
        Add(RegistryEntryHardReferences.ApprovedMatchRules, rules.Approved);
        Add(RegistryEntryHardReferences.ArchivedMatchRules, rules.Archived);

        // ── Звужене конфігурацією: поля шапки й колонки шаблонів, що дивляться на довідник запису ──
        // ⚠ Ціль колонки/поля — сам довідник АБО група типів дозволів (PRMG_), до якої входить тип із цим реєстром шапки:
        // такі колонки теж тримають id його записів.
        var targets = await (
                from member in db.PermitGroupMembers.AsNoTracking()
                join type in db.PermitTypeDefs.AsNoTracking() on member.PermitTypeDefId equals type.Id
                join permitGroup in db.PermitGroups.AsNoTracking() on member.PermitGroupId equals permitGroup.Id
                where type.HeaderRegistryDefId == registryDefId
                select permitGroup.RegistryDefId)
            .ToListAsync(ct).ConfigureAwait(false);
        targets.Add(registryDefId);

        var headerFields = await db.HeaderFieldDefs.AsNoTracking()
            .Where(h => h.LookupRegistryDefId != null && targets.Contains(h.LookupRegistryDefId.Value))
            .Select(h => new { h.Id, h.TemplateVersionId })
            .ToListAsync(ct).ConfigureAwait(false);
        var columns = await (
                from column in db.ColumnDefs.AsNoTracking()
                where column.LookupRegistryDefId != null && targets.Contains(column.LookupRegistryDefId.Value)
                join table in db.TableDefs.AsNoTracking() on column.TableDefId equals table.Id
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                select new { column.Id, sheet.TemplateVersionId })
            .ToListAsync(ct).ConfigureAwait(false);

        // ⚠ Шапка — без звуження за полями: FK тримає значення й тоді, коли поле перевели на інший довідник. Таблиця мала
        // (документ × поле шапки).
        await AddAsync(
            RegistryEntryHardReferences.HeaderValues,
            db.DocumentHeaderValues.AsNoTracking()
                .Where(h => h.ValueRegistryEntryId != null && h.ValueRegistryEntryId == id)
                .OrderBy(h => h.ValueRegistryEntryId)
                .Take(HardReferenceCap).CountAsync(ct)).ConfigureAwait(false);

        var versions = headerFields.Select(h => h.TemplateVersionId).Concat(columns.Select(c => c.TemplateVersionId)).Distinct().ToList();
        if (versions.Count > 0)
        {
            // D-67: зрізи не видаляються ніколи. До створення запису його id у зрізі бути не могло (запас — доба на годинники).
            var since = entry.CreatedAt.AddDays(-1);
            var token = "\"value\":\"" + id.ToString(CultureInfo.InvariantCulture) + "\",\"type\":\"" + RefPayloadType + "\"";
            await AddAsync(
                RegistryEntryHardReferences.Snapshots,
                db.SubmissionSnapshots.AsNoTracking()
                    .Where(s => versions.Contains(s.TemplateVersionId) && s.SubmittedAt >= since && s.PayloadJson.Contains(token))
                    .OrderBy(s => s.Id)
                    .Take(HardReferenceCap).CountAsync(ct)).ConfigureAwait(false);
        }

        if (columns.Count > 0)
        {
            await AddAsync(RegistryEntryHardReferences.ArchivedCells, ArchivedCellsAsync(id, [.. columns.Select(c => c.Id)], ct))
                .ConfigureAwait(false);
        }

        return kinds;
    }

    /// <summary>Тип значення «запис довідника» у payload зрізу (<c>SubmissionPayload.RegistryEntry</c>, Application).</summary>
    private const string RefPayloadType = "ref";

    /// <summary>
    /// Архів року (<c>arc.CellValue</c>, columnstore на <c>DATA_ARCHIVE</c>): таблиця поза моделлю EF і з'являється лише після
    /// <c>12-archive-tables.sql</c> — тому динамічний запит під перевіркою <c>OBJECT_ID</c>. Колонки — лише Lookup на довідник
    /// запису: columnstore відкидає сегменти за min/max <c>ColumnDefId</c> і <c>ValueRegistryEntryId</c>.
    /// The parts of the archived months hold the entry too, as the live ones do: a year that names a purged entry cannot be given back.
    /// </summary>
    private async Task<int> ArchivedCellsAsync(long id, IReadOnlyList<int> columnIds, CancellationToken ct)
    {
        var list = string.Join(",", columnIds.Distinct().Select(c => c.ToString(CultureInfo.InvariantCulture)));
        var sql = $"""
            IF OBJECT_ID(N'arc.CellValue', N'U') IS NULL
                SELECT 0 AS Value;
            ELSE
                EXEC sys.sp_executesql
                    N'SELECT COUNT(*) AS Value FROM (SELECT TOP ({HardReferenceCap}) 1 AS x FROM (
                          SELECT 1 AS x FROM arc.CellValue WHERE ValueRegistryEntryId = @id AND ColumnDefId IN ({list})
                          UNION ALL SELECT 1 FROM arc.CellPermitPart WHERE RegistryEntryId = @id) AS u) AS t;',
                    N'@id int', @id = {id.ToString(CultureInfo.InvariantCulture)};
            """;
#pragma warning disable EF1002 // Список — лише цілі числа з моделі, id — long; рядкових даних у тексті немає.
        var rows = await db.Database.SqlQueryRaw<int>(sql).ToListAsync(ct).ConfigureAwait(false);
#pragma warning restore EF1002
        return rows.Count == 0 ? 0 : rows[0];
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ <c>ExecuteDelete</c> — повз відстеження: відстежений запис (і його значення) після видалення від'єднуються, інакше
    /// наступний <c>SaveChanges</c> цієї одиниці роботи спробував би оновити рядок, якого вже немає. Темпоральні таблиці
    /// (<c>dic.RegistryEntry</c>, <c>dic.RegistryValue</c>) кладуть видалене в свої <c>*History</c> — це слід, а не посилання.
    /// </remarks>
    public async Task<bool> PurgeEntryAsync(long registryEntryId, CancellationToken ct)
    {
        try
        {
            await db.RegistryEntryKeys.Where(k => k.RegistryEntryId == registryEntryId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await db.RegistryExternalKeys.Where(k => k.RegistryEntryId == registryEntryId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await db.RegistryValues.Where(v => v.RegistryEntryId == registryEntryId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await db.RegistryEntries.Where(e => e.Id == registryEntryId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number == 547)
        {
            return false;
        }

        foreach (var tracked in db.ChangeTracker.Entries<RegistryEntry>().Where(e => e.Entity.Id == registryEntryId).ToList())
        {
            tracked.State = EntityState.Detached;
        }

        foreach (var tracked in db.ChangeTracker.Entries<RegistryValue>().Where(e => e.Entity.RegistryEntryId == registryEntryId).ToList())
        {
            tracked.State = EntityState.Detached;
        }

        foreach (var tracked in db.ChangeTracker.Entries<RegistryEntryKey>().Where(e => e.Entity.RegistryEntryId == registryEntryId).ToList())
        {
            tracked.State = EntityState.Detached;
        }

        return true;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RegistryCompositionChild>> ListCompositionChildrenAsync(
        IReadOnlyCollection<long> parentEntryIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(parentEntryIds);

        if (parentEntryIds.Count == 0)
        {
            return [];
        }

        var parents = parentEntryIds.Distinct().ToList();

        // ⚠ Жодного AsNoTracking у джерелах: воно діє на ВЕСЬ запит, і частини повернулися б
        // невідстежуваними — каскад «видаляв» би їх лише в пам'яті. Відстежуються лише записи:
        // значення й поля в проєкцію не потрапляють.
        var rows = await (
                from value in db.RegistryValues
                join field in db.RegistryFieldDefs on value.RegistryFieldDefId equals field.Id
                join child in db.RegistryEntries on value.RegistryEntryId equals child.Id
                where field.RelationKind == RegistryRelationKind.Composition
                      && value.ValueRefEntryId != null
                      && parents.Contains(value.ValueRefEntryId.Value)
                      && !child.IsDeleted
                orderby child.Id
                select new { Child = child, Parent = value.ValueRefEntryId!.Value, field.OnParentDelete })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows
            .Select(r => new RegistryCompositionChild(r.Child, r.Parent, r.OnParentDelete))
            .ToList();
    }

    /// <inheritdoc />
    public async Task<long> NextEntryCodesAsync(int count, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);

        // Той самий спосіб, що `CalculationResultStore.SequenceRangeAsync`: один виклик
        // sp_sequence_get_range на весь пакет замість NEXT VALUE FOR на кожен запис.
        var range = await db.Database
            .SqlQuery<long>($"""
                DECLARE @first sql_variant;
                EXEC sys.sp_sequence_get_range
                    @sequence_name = N'dic.RegistryEntryCodeSeq',
                    @range_size = {(long)count},
                    @range_first_value = @first OUTPUT;
                SELECT CONVERT(bigint, @first) AS Value;
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return range.Single();
    }

    /// <inheritdoc />
    public async Task<UsageResponse> FindDefinitionUsageAsync(
        int registryDefId, int take, CancellationToken ct)
    {
        var total = 0;
        var items = new List<UsageItemDto>();

        // Рахує джерело повністю, а в перелік бере лише те, що ще вміщається.
        // ⚠ Джерело приходить уже ВПОРЯДКОВАНИМ: `OrderBy` після проєкції в
        // конструктор запису EF не перекладає.
        async Task AddAsync(string kind, IQueryable<UsageHit> source)
        {
            total += await source.CountAsync(ct).ConfigureAwait(false);
            if (items.Count >= take)
            {
                return;
            }

            var page = await source.Take(take - items.Count).ToListAsync(ct).ConfigureAwait(false);
            items.AddRange(page.Select(h => new UsageItemDto(
                kind, h.Id.ToString(CultureInfo.InvariantCulture), h.Label, h.Route, h.DisplayName())));
        }

        await AddAsync(
            UsageKinds.TemplateColumn,
            from column in db.ColumnDefs.AsNoTracking()
            where column.LookupRegistryDefId == registryDefId && !column.IsDeleted
            join table in db.TableDefs.AsNoTracking() on column.TableDefId equals table.Id
            join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
            where !table.IsDeleted && !sheet.IsDeleted
            join version in db.TemplateVersions.AsNoTracking()
                on sheet.TemplateVersionId equals version.Id
            orderby column.Id
            select new UsageHit(
                column.Id,
                table.Code + "." + column.Code,
                "/admin/templates/" + version.TemplateId + "/versions/" + version.Id,
                column.HeaderL10n,
                null))
            .ConfigureAwait(false);

        await AddAsync(
            UsageKinds.TemplateHeaderField,
            from field in db.HeaderFieldDefs.AsNoTracking()
            where field.LookupRegistryDefId == registryDefId && !field.IsDeleted
            join version in db.TemplateVersions.AsNoTracking() on field.TemplateVersionId equals version.Id
            join template in db.Templates.AsNoTracking() on version.TemplateId equals template.Id
            orderby field.Id
            select new UsageHit(
                field.Id,
                template.Code + "." + field.Code,
                "/admin/templates/" + version.TemplateId + "/versions/" + version.Id,
                field.LabelL10n,
                null))
            .ConfigureAwait(false);

        // ⚠ Поле ВЛАСНОГО довідника, що вказує на нього ж (ієрархія), теж
        // рахується: воно так само перестане резолвитися, якщо довідник
        // перевипустити. Підпис показує довідник-власника, тож рядок читається.
        await AddAsync(
            UsageKinds.RegistryField,
            from field in db.RegistryFieldDefs.AsNoTracking()
            where field.RefRegistryDefId == registryDefId
            join owner in db.RegistryDefs.AsNoTracking() on field.RegistryDefId equals owner.Id
            orderby field.Id
            select new UsageHit(
                field.Id,
                owner.Code + "." + field.Code,
                "/admin/registries/" + owner.Code + "/definition",
                field.NameL10n,
                null))
            .ConfigureAwait(false);

        // Методологія посилається не на довідник, а на його ЗАПИС
        // (`MethodologySubstance.SubstanceEntryId`, ФВ-8.8) — тому join через
        // `dic.RegistryEntry`, а не колонка з `RegistryDefId`.
        await AddAsync(
            UsageKinds.MethodologySubstance,
            from substance in db.MethodologySubstances.AsNoTracking()
            join entry in db.RegistryEntries.AsNoTracking()
                on substance.SubstanceEntryId equals entry.Id
            where entry.RegistryDefId == registryDefId
            join version in db.MethodologyVersions.AsNoTracking()
                on substance.MethodologyVersionId equals version.Id
            join methodology in db.Methodologies.AsNoTracking()
                on version.MethodologyId equals methodology.Id
            orderby substance.Id
            select new UsageHit(
                substance.Id,
                entry.Code,
                "/admin/methodologies/" + version.MethodologyId + "/versions",
                methodology.NameL10n,
                null))
            .ConfigureAwait(false);

        await AddAsync(
            UsageKinds.SourceEntity,
            db.SourceEntities
                .AsNoTracking()
                .Where(entity => entity.RegistryDefId == registryDefId)
                .OrderBy(entity => entity.Id)
                .Select(entity => new UsageHit(
                    entity.Id, entity.Code, "/admin/sources", null, entity.DisplayName)))
            .ConfigureAwait(false);

        // ФВ-8.14: формули й правила, що ЧИТАЮТЬ довідник (ребра `cfg.RegistryUse`, які пише публікація джерела).
        // ⚠ Одне джерело має по ребру на кожне прочитане поле — EXISTS дає один рядок на джерело, а не на ребро.
        var uses = db.RegistryUses.AsNoTracking().Where(u => u.RegistryDefId == registryDefId);

        await AddAsync(
            UsageKinds.TemplateFormula,
            from formula in db.FormulaDefs.AsNoTracking()
            where uses.Any(u => u.SourceKind == RegistryUse.TemplateFormulaSource && u.SourceId == formula.Id)
            join table in db.TableDefs.AsNoTracking() on formula.TableDefId equals table.Id
            join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
            join version in db.TemplateVersions.AsNoTracking() on sheet.TemplateVersionId equals version.Id
            orderby formula.Id
            select new UsageHit(
                formula.Id,
                table.Code + "." + (db.ColumnDefs.Where(c => c.Id == formula.ColumnDefId).Select(c => c.Code).FirstOrDefault() ?? "*"),
                "/admin/templates/" + version.TemplateId + "/versions/" + version.Id,
                table.NameL10n,
                null))
            .ConfigureAwait(false);

        await AddAsync(
            UsageKinds.RegistryRule,
            from rule in db.RegistryRuleDefs.AsNoTracking()
            where uses.Any(u => u.SourceKind == RegistryUse.RegistryRuleSource && u.SourceId == rule.Id)
            join owner in db.RegistryDefs.AsNoTracking() on rule.RegistryDefId equals owner.Id
            orderby rule.Id
            select new UsageHit(
                rule.Id, owner.Code + "." + rule.Code, "/admin/registries/" + owner.Code + "/definition", owner.NameL10n, null))
            .ConfigureAwait(false);

        // Формула методики адресується парою (версія, код формули): Id рядка — «версія:код», як у
        // FindFieldChainConsumersAsync, тому власний підрахунок, а не `AddAsync` з цілим Id.
        var pairs = uses
            // The substance list has its own usage kind above (UsageKinds.MethodologySubstance): its record is shown only when the
            // registry comes from the entries the version's constants are narrowed to.
            .Where(use => use.SourceKind == RegistryUse.MethodologyVersionSource
                          && (use.FormulaCode != MethodologyImplicitRegistryUses.Substances
                              || !db.MethodologySubstances.Any(s => s.MethodologyVersionId == use.SourceId
                                                                    && db.RegistryEntries.Any(e => e.Id == s.SubstanceEntryId
                                                                                                   && e.RegistryDefId == registryDefId))))
            .Select(use => new { use.SourceId, use.FormulaCode })
            .Distinct();
        var methodologyFormulas =
            from pair in pairs
            join version in db.MethodologyVersions.AsNoTracking() on pair.SourceId equals version.Id
            join methodology in db.Methodologies.AsNoTracking() on version.MethodologyId equals methodology.Id
            select new
            {
                VersionId = version.Id,
                pair.FormulaCode,
                version.MethodologyId,
                MethodologyCode = methodology.Code,
                version.Version,
                methodology.NameL10n,
            };

        total += await methodologyFormulas.CountAsync(ct).ConfigureAwait(false);
        if (items.Count < take)
        {
            var page = await methodologyFormulas
                .OrderBy(f => f.VersionId).ThenBy(f => f.FormulaCode)
                .Take(take - items.Count)
                .ToListAsync(ct).ConfigureAwait(false);
            items.AddRange(page.Select(f => new UsageItemDto(
                f.FormulaCode switch
                {
                    MethodologyImplicitRegistryUses.RowFilter => UsageKinds.MethodologyRowFilter,
                    MethodologyImplicitRegistryUses.Substances => UsageKinds.MethodologyConstant,
                    RegistryReadReasons.PossibleLookupColumn => UsageKinds.MethodologyPossibleRead,
                    { } mark when mark.StartsWith(RegistryReadReasons.Mark, StringComparison.Ordinal) => UsageKinds.MethodologyIndirectRead,
                    _ => UsageKinds.MethodologyFormula,
                },
                f.VersionId.ToString(CultureInfo.InvariantCulture) + ":" + f.FormulaCode,

                // An implicit use has no formula code: the kind says how the version uses the registry.
                f.MethodologyCode + " v" + f.Version
                    + (f.FormulaCode?.StartsWith(RegistryReadReasons.Mark, StringComparison.Ordinal) ?? true
                        ? string.Empty
                        : "." + f.FormulaCode),
                "/admin/methodologies/" + f.MethodologyId.ToString(CultureInfo.InvariantCulture) + "/versions",
                string.IsNullOrWhiteSpace(f.NameL10n.Get("uk")) ? null : f.NameL10n.Get("uk"))));
        }

        // Дані: один рядок на таблицю, без підрахунку (див. порт).
        //
        // ⛔ R-05: запит іде ВІД записів довідника до комірок, а не навпаки, і
        // `IS NOT NULL` стоїть явно. Доти EXISTS по doc.CellValue з корельованим
        // підзапитом до записів оптимізатор виконував як скан усіх комірок із
        // пошуком запису на кожну: на стенді (2.06 млн комірок) — 7.4 с і 3 млн
        // читань dic.RegistryEntry, навіть для довідника, на який не посилається
        // ніхто. Тепер вартість обмежена записами ЦЬОГО довідника, а кожен
        // пошук комірки — seek по IX_CellValue_RegistryEntry (фільтр
        // `IS NOT NULL`: явний предикат гарантує, що фільтрований індекс
        // зіставиться за будь-якої форми плану). PeriodKey не додається — див.
        // CountReferencesAsync: питання глобальне за змістом.
        var inCells = await db.RegistryEntries
            .AsNoTracking()
            .TagWith(WhereUsedCellsTag)
            .AnyAsync(
                entry => entry.RegistryDefId == registryDefId
                         && db.CellValues.Any(
                             cell => cell.ValueRegistryEntryId != null
                                     && cell.ValueRegistryEntryId == entry.Id),
                ct)
            .ConfigureAwait(false)
            || await ArchivedEntryUsage.HasCellsOfRegistryAsync(db, registryDefId, ct).ConfigureAwait(false);

        if (inCells)
        {
            total++;
            if (items.Count < take)
            {
                // ⛔ X-11: тут стояло ім'я таблиці сховища (`doc.CellValue`) і як
                // ідентифікатор, і як підпис — людина читала «STORED DATA ·
                // doc.CellValue». Вид `data` клієнт підписує сам; підпис тут —
                // лише людський запасний текст для інших споживачів відповіді.
                items.Add(new UsageItemDto(UsageKinds.Data, "cells", "Values in document cells", null));
            }
        }

        return new UsageResponse(total, items);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// ⛔ Два запити, і лише перший торкається комірок. Перший — множина Id документів ОДНИМ проходом:
    /// <c>комірки живих рядків UNION шапка</c>, без Document; комірки — seek по фільтрованому
    /// <c>IX_CellValue_RegistryEntry</c>. Документів одиниці-десятки (на копії Land їх 93 усього). Другий — по цій
    /// множині (JSON-параметр) фільтр проєктів і підписи; лічильник — розмір результату, сторінка — його початок.
    /// </para>
    /// <para>
    /// ⛔ F13 p227: доти стояло <c>Document WHERE … AND (Id IN (SELECT … CellValue …) OR Id IN (SELECT … шапка))</c>,
    /// і двічі (лічильник + сторінка). OR над корельованими IN оптимізатор не розкладав на seek-и: HSE401_REGION/7525
    /// (6270 комірок, 1 документ) — 13–15 с на тихому стенді й 503 під перерахунком. Сторож —
    /// <c>RegistryEntryUsageTests.Комірки_проходяться_одним_запитом…</c>.
    /// </para>
    /// Логічно видалені рядки таблиць не рахуються (як у <c>PermitStore.FindUsagesAsync</c>). Копії аркушів —
    /// навмисно разом з оригіналами: будь-яке значення — використання.
    /// </remarks>
    public async Task<UsageResponse> FindEntryDocumentsAsync(
        long registryEntryId, IReadOnlyCollection<int> projectIds, int take, CancellationToken ct, IReadOnlyCollection<long>? seen = null)
    {
        ArgumentNullException.ThrowIfNull(projectIds);

        var projects = projectIds.ToList();
        if (projects.Count == 0)
        {
            return new UsageResponse(0, []);
        }

        var ids = seen?.ToList() ?? await DocumentsOfEntryAsync(registryEntryId, ct).ConfigureAwait(false);
        if (ids.Count == 0)
        {
            return new UsageResponse(0, []);
        }

        // Видимість і підписи — по малому набору одним JSON-параметром (OPENJSON): без стелі 2100 параметрів і
        // без IN-списку з тисяч констант. Лічильник — розмір відібраного, сторінка — його початок.
        var visible = await (
                from document in db.Documents.AsNoTracking()
                where EF.Parameter(ids).Contains(document.Id) && projects.Contains(document.ProjectId)
                join project in db.Projects.AsNoTracking() on document.ProjectId equals project.Id
                orderby document.Id
                select new { document.Id, document.BusinessKey, project.NameL10n })
            .ToListAsync(ct).ConfigureAwait(false);
        var page = visible.Take(take);

        return new UsageResponse(visible.Count, [.. page.Select(d => new UsageItemDto(
            UsageKinds.Document,
            d.Id.ToString(CultureInfo.InvariantCulture),
            d.BusinessKey,
            "/documents/" + d.Id.ToString(CultureInfo.InvariantCulture),
            new UsageHit(0, string.Empty, null, d.NameL10n, null).DisplayName()))]);
    }

    /// <summary>The documents of all projects that use the entry: in a cell, the header, the history or the archive.</summary>
    private async Task<List<long>> DocumentsOfEntryAsync(long registryEntryId, CancellationToken ct)
    {
        var fromCells =
            from cell in db.CellValues.AsNoTracking()
            where cell.ValueRegistryEntryId != null && cell.ValueRegistryEntryId == registryEntryId
            join row in SoughtRows.ById(db)
                on new { cell.PeriodKeyValue, Id = cell.TableRowId } equals new { row.PeriodKeyValue, row.Id }
            where !row.IsDeleted
            join instance in SoughtRows.TablesById(db)
                on new { row.PeriodKeyValue, Id = row.TableInstanceId } equals new { instance.PeriodKeyValue, instance.Id }
            select instance.DocumentId;

        var fromHeader = db.DocumentHeaderValues.AsNoTracking()
            .Where(v => v.ValueRegistryEntryId == registryEntryId)
            .Select(v => v.DocumentId);

        // ⛔ C-13: пізніший дозвіл з історії рядка/шапки (j) — теж використання документом, хоч у комірці його немає.
        // ⛔ B56: лише живі цілі (видалений логічно рядок — не використання, як у комірках) і частини поділених місяців теж —
        // те саме правило, що в картці дозволу (PermitHistoryUsage). Періоду тут немає — ValidFrom не звужує.
        var tables = await PermitHistoryUsage.TablesOfEntriesAsync(db, [registryEntryId], ct).ConfigureAwait(false);
        var entries = PermitHistoryUsage.Entries([registryEntryId]);
        var fromPermitHistory = PermitHistoryUsage.LiveSegments(db, tables, entries)
            .Where(s => s.RegistryEntryId == registryEntryId)
            .Select(s => s.DocumentId)
            .Union(PermitHistoryUsage.LiveParts(db, tables, entries)
                .Where(p => p.RegistryEntryId == registryEntryId)
                .Select(p => p.DocumentId));

        // ⛔ Множина Id — ОКРЕМИМ запитом, без з'єднання з Document. Щойно Document (93 рядки на Land) стоїть у
        // тому ж запиті, оптимізатор робить його зовнішнім і проштовхує з'єднання в обидві гілки UNION — знову
        // корельований прохід по комірках на кожен документ: на копії Land 7525 — 8.7 с, 576 841 скан TableInstance.
        // UNION (не Concat) — дедуплікація ще в SQL; документів, а не комірок, тож список малий.
        // An archived year uses the entry too: its cells, parts and rows are not in the live tables any more.
        var archived = await ArchivedEntryUsage.DocumentsAsync(db, [registryEntryId], tables, ct).ConfigureAwait(false);
        return (await fromCells.Union(fromHeader).Union(fromPermitHistory).ToListAsync(ct).ConfigureAwait(false))
            .Union(archived.Select(a => a.DocumentId)).ToList();
    }

    /// <inheritdoc />
    public async Task<UsageResponse> FindFieldChainConsumersAsync(
        int registryDefId, IReadOnlyCollection<string> fieldCodes, IReadOnlyCollection<int> switchedOffRuleIds, int take,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fieldCodes);
        ArgumentNullException.ThrowIfNull(switchedOffRuleIds);

        if (fieldCodes.Count == 0)
        {
            return new UsageResponse(0, []);
        }

        var prefixes = fieldCodes.Select(c => c + ".").ToList();
        var edges = await db.RegistryUses
            .AsNoTracking()
            .Where(u => u.RegistryDefId == registryDefId && u.FieldPath != null)
            .Select(u => new { u.SourceKind, u.SourceId, u.FormulaCode, u.FieldPath })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Фільтр за префіксом — у пам'яті: ребер довідника небагато, а регістронезалежне
        // порівняння тут має збігатися з тим, як шлях розбирає компілятор виразів.
        var hits = edges
            .Where(e => prefixes.Exists(p => e.FieldPath!.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            .Select(e => (e.SourceKind, e.SourceId, e.FormulaCode))
            .Distinct()
            .ToList();

        var items = new List<UsageItemDto>();

        // The same versions count as for the retirement of a field: those that a month not approved yet takes, and the newest published.
        var readers = new RegistryFieldReaderStore(db);
        var months = hits.Exists(h => h.SourceKind != RegistryUse.RegistryRuleSource)
            ? await readers.ListUnapprovedMonthsAsync((clock ?? new SystemClock()).UtcNow, ct).ConfigureAwait(false)
            : [];

        var ruleIds = hits.Where(h => h.SourceKind == 2).Select(h => h.SourceId).Except(switchedOffRuleIds).ToList();
        if (ruleIds.Count > 0)
        {
            var rules = await (
                    from rule in db.RegistryRuleDefs.AsNoTracking()
                    // A rule that is off checks nothing; switched on again, it is compiled against the target of that time.
                    where ruleIds.Contains(rule.Id) && rule.IsActive
                    join owner in db.RegistryDefs.AsNoTracking() on rule.RegistryDefId equals owner.Id
                    orderby owner.Code, rule.Code
                    select new { rule.Id, Owner = owner.Code, Rule = rule.Code })
                .ToListAsync(ct).ConfigureAwait(false);
            // Власного виду для правила довідника в `UsageKinds` немає (каталог клієнта, сторож
            // UsageKindsTests): це лише деталі відмови, тож вид — найближчий, `registryField`,
            // а правило однозначно читається з підпису «ВЛАСНИК.правило».
            items.AddRange(rules.Select(r => new UsageItemDto(
                UsageKinds.RegistryField,
                r.Id.ToString(CultureInfo.InvariantCulture),
                r.Owner + "." + r.Rule,
                "/admin/registries/" + r.Owner + "/definition")));
        }

        var formulaIds = hits.Where(h => h.SourceKind == 0).Select(h => h.SourceId).ToList();
        if (formulaIds.Count > 0)
        {
            var current = (await readers.ListCurrentTemplateVersionsAsync(months, ct).ConfigureAwait(false)).Keys.ToList();
            var formulas = await (
                    from formula in db.FormulaDefs.AsNoTracking()
                    where formulaIds.Contains(formula.Id) && !formula.IsDeleted
                    join table in db.TableDefs.AsNoTracking() on formula.TableDefId equals table.Id
                    join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                    where !table.IsDeleted && !sheet.IsDeleted && current.Contains(sheet.TemplateVersionId)
                    orderby table.Code, formula.Id
                    select new { formula.Id, Table = table.Code })
                .ToListAsync(ct).ConfigureAwait(false);
            items.AddRange(formulas.Select(f => new UsageItemDto(
                UsageKinds.TemplateFormula,
                f.Id.ToString(CultureInfo.InvariantCulture),
                f.Table + "#" + f.Id.ToString(CultureInfo.InvariantCulture),
                null)));
        }

        var methodologyHits = hits.Where(h => h.SourceKind == 1).ToList();
        if (methodologyHits.Count > 0)
        {
            var current = CurrentMethodologyVersions
                .Of(
                    await readers.ListMethodologyVersionsAsync([registryDefId], ct).ConfigureAwait(false),
                    [.. months.Select(m => (m.Start, m.End))])
                .Select(v => v.Version.Id).ToHashSet();
            var versionIds = methodologyHits.Select(h => h.SourceId).Where(current.Contains).Distinct().ToList();
            var versions = await (
                    from version in db.MethodologyVersions.AsNoTracking()
                    where versionIds.Contains(version.Id)
                    join methodology in db.Methodologies.AsNoTracking() on version.MethodologyId equals methodology.Id
                    select new { version.Id, version.MethodologyId, Methodology = methodology.Code, version.Version })
                .ToListAsync(ct).ConfigureAwait(false);
            items.AddRange(methodologyHits
                .Join(versions, h => h.SourceId, v => v.Id, (h, v) => new UsageItemDto(
                    UsageKinds.MethodologyFormula,
                    v.Id.ToString(CultureInfo.InvariantCulture) + ":" + h.FormulaCode,
                    v.Methodology + " v" + v.Version + (h.FormulaCode is null ? string.Empty : "." + h.FormulaCode),
                    "/admin/methodologies/" + v.MethodologyId + "/versions"))
                .OrderBy(i => i.Label, StringComparer.Ordinal));
        }

        return new UsageResponse(items.Count, items.Take(take).ToList());
    }

    /// <inheritdoc />
    public Task<bool> HasOpenPeriodAsync(CancellationToken ct)
        => db.Periods.AnyAsync(
            p => p.State == PeriodState.Open || p.State == PeriodState.Grace, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<RegistryValue>> ListValuesAsync(
        long registryEntryId, CancellationToken ct)
        => await db.RegistryValues
                   .Where(v => v.RegistryEntryId == registryEntryId)
                   .OrderBy(v => v.Id)
                   .ToListAsync(ct)
                   .ConfigureAwait(false);

    /// <inheritdoc />
    public void Add(RegistryEntry entry) => db.RegistryEntries.Add(entry);

    /// <inheritdoc />
    public void AddValue(RegistryValue value) => db.RegistryValues.Add(value);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Без <c>AsNoTracking</c>: правила читає й обробник збереження, і
    /// відстеження тут потрібне, щоб правку наявного правила було чим записати.
    /// Правил на довідник одиниці — ціна відстеження нульова.
    /// </remarks>
    public async Task<IReadOnlyList<RegistryRuleDef>> ListRulesAsync(
        int registryDefId, CancellationToken ct)
        => await db.RegistryRuleDefs
                   .Where(r => r.RegistryDefId == registryDefId)
                   .OrderBy(r => r.RuleKind)
                   .ThenBy(r => r.Code)
                   .ToListAsync(ct)
                   .ConfigureAwait(false);

    /// <inheritdoc />
    public void AddRule(RegistryRuleDef rule) => db.RegistryRuleDefs.Add(rule);

    /// <inheritdoc />
    public async Task<IReadOnlyList<RegistryFieldMapping>> ListFieldMappingsAsync(
        int registryDefId, CancellationToken ct)
    {
        // ⛔ Ціль мапінгу — ПОЛЕ довідника (`TargetKind = 1`), і саме через
        // поле він зв'язується з довідником: у `ext.EntityFieldMap` немає
        // колонки `RegistryDefId`, а `ext.SourceEntity.RegistryDefId` каже
        // лише, звідки збирають — не куди лягає значення.
        var query =
            from map in db.EntityFieldMaps.AsNoTracking()
            join field in db.RegistryFieldDefs.AsNoTracking()
                on map.TargetRegistryFieldDefId equals field.Id
            join entity in db.SourceEntities.AsNoTracking()
                on map.SourceEntityId equals entity.Id
            where field.RegistryDefId == registryDefId
            join sourceUnit in db.Units.AsNoTracking()
                on map.SourceUnitId equals sourceUnit.Id into sourceUnits
            from sourceUnit in sourceUnits.DefaultIfEmpty()
            join targetUnit in db.Units.AsNoTracking()
                on map.TargetUnitId equals targetUnit.Id into targetUnits
            from targetUnit in targetUnits.DefaultIfEmpty()
            orderby entity.Code, map.SourceField
            select new RegistryFieldMapping(
                map.Id,
                field.Id,
                entity.Code,
                map.SourceField,
                map.TransformCode,
                sourceUnit == null ? null : sourceUnit.Code,
                targetUnit == null ? null : targetUnit.Code,
                map.IsActive);

        return await query.ToListAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RegistryLinkKindStat>> ListLinkKindsAsync(
        int registryDefId, CancellationToken ct)
    {
        // ⚠ Зв'язок зараховується довіднику з ОБОХ боків: `Permit → Pollutant`
        // для довідника речовин так само його зв'язок, як і для дозволів.
        // Дивитися лише праворуч (як `ListInboundLinksAsync`) тут не можна:
        // конструктор дозволів показав би порожній перелік зв'язків саме там,
        // де їх найбільше.
        var query =
            from link in db.RegistryEntryLinks.AsNoTracking()
            join left in db.RegistryEntries.AsNoTracking() on link.LeftEntryId equals left.Id
            join right in db.RegistryEntries.AsNoTracking() on link.RightEntryId equals right.Id
            where left.RegistryDefId == registryDefId || right.RegistryDefId == registryDefId
            group link by link.LinkKind into kinds
            orderby kinds.Key
            select new RegistryLinkKindStat(kinds.Key, kinds.Count());

        return await query.ToListAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Набір ріжеться на шматки <see cref="LookupChunkSize"/>: імпорт на
    /// 1 МБ — це десятки тисяч кодів, а параметрів у запиті не більше 2100.
    /// На звичайному файлі (до тисячі рядків) це рівно один запит.
    /// </remarks>
    public async Task<IReadOnlyList<RegistryEntry>> FindEntriesByCodesAsync(
        int registryDefId, IReadOnlyCollection<string> codes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(codes);

        var found = new List<RegistryEntry>();
        foreach (var chunk in codes.Distinct(StringComparer.OrdinalIgnoreCase).Chunk(LookupChunkSize))
        {
            var wanted = chunk.ToList();
            found.AddRange(await db.RegistryEntries
                .Where(e => e.RegistryDefId == registryDefId && wanted.Contains(e.Code))
                .TagWith(RegistryReadTags.EntryCodes)
                .ToListAsync(ct)
                .ConfigureAwait(false));
        }

        return found;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RegistryEntry>> FindEntriesByIdsAsync(
        IReadOnlyCollection<long> registryEntryIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registryEntryIds);

        var found = new List<RegistryEntry>();
        foreach (var chunk in registryEntryIds.Distinct().Chunk(LookupChunkSize))
        {
            var wanted = chunk.ToList();
            found.AddRange(await db.RegistryEntries
                .Where(e => wanted.Contains(e.Id))
                .ToListAsync(ct)
                .ConfigureAwait(false));
        }

        return found;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RegistryValue>> ListValuesForEntriesAsync(
        IReadOnlyCollection<long> registryEntryIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registryEntryIds);

        var found = new List<RegistryValue>();
        foreach (var chunk in registryEntryIds.Distinct().Chunk(LookupChunkSize))
        {
            var wanted = chunk.ToList();
            found.AddRange(await db.RegistryValues
                .Where(v => wanted.Contains(v.RegistryEntryId))
                .OrderBy(v => v.Id)
                .ToListAsync(ct)
                .ConfigureAwait(false));
        }

        return found;
    }

    /// <inheritdoc />
    public async Task ReplaceRuleUsesAsync(
        int ruleRegistryDefId, IReadOnlyCollection<RegistryUse> uses, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(uses);

        // ⚠ Ребра шукаються за ПРАВИЛАМИ довідника, а не за RegistryDefId ребра: правило читає й
        // ІНШІ довідники (склад кейсу, ціль CrossRegistry), і їхні ребра — теж цього правила.
        var ruleIds = db.RegistryRuleDefs
            .Where(r => r.RegistryDefId == ruleRegistryDefId)
            .Select(r => r.Id);
        var stale = await db.RegistryUses
            .Where(u => u.SourceKind == RegistryUse.RegistryRuleSource && ruleIds.Contains(u.SourceId))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        db.RegistryUses.RemoveRange(stale);
        db.RegistryUses.AddRange(uses);
    }

    /// <summary>Проміжний рядок пошуку посилань на визначення довідника.</summary>
    /// <summary>Проєкція одного посилання; <c>Title</c>/<c>Plain</c> — джерела читабельної назви (ФВ-8.14).</summary>
    private sealed record UsageHit(
        int Id, string Label, string? Route, LocalizedText? Title, string? Plain)
    {
        /// <summary>Назва для людини; <c>null</c> — назви немає (клієнт показує код).</summary>
        public string? DisplayName()
        {
            var name = Plain ?? Title?.Get("uk");
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }
    }
}



