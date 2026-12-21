using Ecr.Application.Documents.Dto;

namespace Ecr.Application.Ports;

/// <summary>Зведення переліку документів за період (<c>BE-09</c>).</summary>
/// <remarks>
/// ⚠ Окремий порт, а не метод <see cref="IDocumentStore"/>: нова функція — у
/// новому файлі, і тринадцять тестових підробок сховища документів не мусять
/// знати про смугу лічильників.
/// </remarks>
public interface IDocumentListSummaryStore
{
    /// <summary>Лічильники ОДНИМ агрегованим запитом, без завантаження переліку.</summary>
    /// <param name="projectId">Фільтр за проєктом; <c>null</c> — усі видимі.</param>
    /// <param name="periodKey">Період: стан аркушів і підсумок перевірки існують лише в ньому.</param>
    /// <param name="visibleProjectIds">
    /// Проєкти з грантом читання — ТА САМА межа, що в
    /// <see cref="IDocumentStore.ListAsync"/>; <c>null</c> — без межі (лише
    /// для перевірок самого запиту).
    /// </param>
    /// <param name="restrictions">
    /// Аркуші, схованих від читача: їхній стан не рахується; документи проєктів зі звуженням
    /// не потрапляють у «З зауваженнями» (збережений підсумок — по всьому документу).
    /// <c>null</c> — читач без обмежень, лічильники як є.
    /// </param>
    /// <param name="currentUserId">Користувач для <c>StaleResultsMineCount</c> (правки цього користувача); <c>null</c> — «моїх» немає.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<DocumentListSummaryResponse> SummarizeAsync(
        int? projectId, int periodKey, IReadOnlyCollection<int>? visibleProjectIds,
        SummaryRestrictions? restrictions, int? currentUserId, CancellationToken ct);

    /// <summary>
    /// ✎ 2026-11-07 Period clarity: counters for the YEAR — in ONE aggregated query, by the same rule as the list's
    /// state filter for the year (<c>02-contracts.md</c>, "Period clarity"): a cell is "a visible composition sheet × a started
    /// (not <c>Scheduled</c>) project period in the year".
    /// </summary>
    /// <param name="projectId">Фільтр за проєктом; <c>null</c> — усі видимі.</param>
    /// <param name="year">Рік.</param>
    /// <param name="visibleProjectIds">Межа грантів, як у <see cref="SummarizeAsync"/>.</param>
    /// <param name="restrictions">Обмеження читача, як у <see cref="SummarizeAsync"/>.</param>
    /// <param name="currentUserId">
    /// ✎ g4: користувач для <c>StaleResultsMineCount</c> року (застарілі його правками хоч в одному періоді року);
    /// <c>null</c> — «моїх» немає.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    public Task<DocumentListSummaryResponse> SummarizeYearAsync(
        int? projectId, int year, IReadOnlyCollection<int>? visibleProjectIds,
        SummaryRestrictions? restrictions, int? currentUserId, CancellationToken ct);

    /// <summary>
    /// One document of each "project × document template" slice — to build the slice's read boundaries. ⛔ Not one per
    /// project: the structure of a document of another template differs, and the boundaries of a foreign template would hide its sheets (or fail to hide forbidden ones).
    /// </summary>
    /// <param name="projectIds">Projects.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyDictionary<DocumentSlice, long>> SampleDocumentPerSliceAsync(
        IReadOnlyCollection<int> projectIds, CancellationToken ct);

    /// <summary>
    /// ✎ P-1129-ACCESS (3a, B2): по одному ВЛАСНОМУ документу користувача (<c>CreatedByUserId</c>) у кожному зрізі проєктів —
    /// межі ролі в проєкті режиму власника рахуються за власним документом, не за чужим. Немає власного — зрізу немає.
    /// </summary>
    /// <param name="projectIds">Проєкти режиму власника.</param>
    /// <param name="ownerUserId">Власник.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyDictionary<DocumentSlice, long>> SampleOwnDocumentPerSliceAsync(
        IReadOnlyCollection<int> projectIds, int ownerUserId, CancellationToken ct);
}

/// <summary>Reader restrictions for the summary: hidden sheets and "project × template" slices with narrowing.</summary>
/// <param name="HiddenSheets">"Slice, sheet code" pairs the reader does not see (the sheet code belongs to the template, not the project).</param>
/// <param name="NarrowedSlices">Slices where the reader does not see at least something (a sheet, table or column).</param>
/// <param name="Participants">
/// D-444 (AN-131): документи, відкриті читачеві наданням учасника, — ДОДАТКОВО до проєктів; <c>null</c> — немає.
/// </param>
/// <param name="OwnedProjects">
/// ✎ P-1129-ACCESS (3a): проєкти режиму власника, де читач (<c>currentUserId</c> зведення) бачить лише ВЛАСНІ документи —
/// додатково до «повних» проєктів, парою «проєкт ∧ <c>CreatedByUserId</c> = читач»; межі — ті самі пари
/// <paramref name="HiddenSheets"/>/<paramref name="NarrowedSlices"/> (пораховані за власним документом). <c>null</c> — немає.
/// </param>
/// <param name="RoleScope">✎ P-1201-LIMITS (R3): межа звуженої ролі заступника чи супервізора (як у переліку); <c>null</c> — немає.</param>
public sealed record SummaryRestrictions(
    IReadOnlyCollection<(DocumentSlice Slice, string SheetCode)> HiddenSheets,
    IReadOnlyCollection<DocumentSlice> NarrowedSlices,
    ParticipantSummaryScope? Participants = null,
    IReadOnlyCollection<int>? OwnedProjects = null,
    DocumentRoleScope? RoleScope = null);

/// <summary>
/// D-444 (AN-131): participant documents in the summary — the same set the list adds (<c>DocumentParticipationFilter</c>).
/// </summary>
/// <param name="DocumentIds">Documents with an active participant grant.</param>
/// <param name="DeniedProjectIds">Projects with a role denial: no grant opens their documents.</param>
/// <param name="HiddenSheets">
/// "Document, sheet code" pairs that the participant does not see in THIS document: the grant document's boundaries are its own (not the project's).
/// </param>
/// <param name="WholeDocumentIds">
/// ✎ D-446: документи-надання, які учасник бачить ЦІЛКОМ (жодного схованого аркуша, таблиці чи колонки), — лише вони
/// входять у лічильники застарілих результатів (та сама множина, що в переліку під фільтром <c>resultsStale</c>);
/// <c>null</c> — жодного.
/// </param>
/// <param name="IssueDocumentIds">
/// ✎ P45: документи-надання, у межах яких учасник не має жодної схованої таблиці чи колонки, — кандидати в «З
/// зауваженнями»; запит додатково відкидає документ, де схований хоч один аркуш його СКЛАДУ. Разом це рівно умова, за
/// якої рядок переліку показує <c>errorCount</c> (<c>DocumentSheetVisibility.For</c>: <c>IsNarrowed</c> по аркушах
/// складу); <c>null</c> — жодного.
/// </param>
/// <remarks>
/// ✎ P45 (борг D-446): документ-надання входить у «З зауваженнями» за тим самим правилом, що й лічильник помилок у його
/// рядку: видно учасникові цілком у межах складу — рахується; схована таблиця, колонка чи аркуш складу — ні (збережений
/// підсумок — по ВСЬОМУ документу, і рядок теж показує <c>null</c>). Документ-надання рахується за власними межами й
/// тоді, коли його проєкт видимий за роллю: рядок учасника бере межі документа, а не проєкту.
/// ✎ D-446: застарілість — теж по всьому документу, тож у лічильник застарілих документ-надання входить лише тоді, коли
/// учасник бачить його цілком (<paramref name="WholeDocumentIds"/>); частково схований — ні тут, ні у фільтрі переліку
/// <c>resultsStale</c> (рядок — <c>null</c>). Лічильника пізніх правок смуга не має.
/// </remarks>
public sealed record ParticipantSummaryScope(
    IReadOnlyCollection<long> DocumentIds,
    IReadOnlyCollection<int> DeniedProjectIds,
    IReadOnlyCollection<(long DocumentId, string SheetCode)> HiddenSheets,
    IReadOnlyCollection<long>? WholeDocumentIds = null,
    IReadOnlyCollection<long>? IssueDocumentIds = null);
