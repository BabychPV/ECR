// src/Ecr.Application/Ports/IRegistryImpactRecalculationJob.cs
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Ecr.Application.Ports;

/// <summary>
/// Маркер батьківської задачі «перерахувати документи, зачеплені правкою довідника» (RT-25,
/// FEATURE-REGISTRY-TABLES §5.10): один <c>jobId</c> на набір документів.
/// </summary>
/// <remarks>
/// ⚠ Потрібен із тієї самої причини, що й решта маркерів: планувальник приймає ТИП, а прикладний шар
/// не бачить реалізацій з інфраструктури. Задача сама НІЧОГО не рахує — розкладає набір на
/// <see cref="ICalculationTrigger"/> (окремий <see cref="IRecalculationJob"/> на документ і період,
/// злиття без витіснення), тож «готово» означає «поставлено в чергу», а не «перераховано».
/// </remarks>
public interface IRegistryImpactRecalculationJob : IBackgroundJob;

/// <summary>Завдання на перерахунок зачеплених правкою довідника документів.</summary>
/// <param name="RegistryDefId">Довідник, правку якого обробляємо.</param>
/// <param name="DocumentIds">
/// Документи, яких стосується запуск; вже розв'язаний і перевірений за правами перелік.
/// </param>
/// <param name="Reason">Причина від людини — для журналу задач.</param>
/// <param name="Year">
/// HSE400 3b: змінився документ-джерело даних довідника — рік періодів, у яких шукати залежні документи; тоді
/// <paramref name="DocumentIds"/> порожній — набір визначає задача під час виконання.
/// </param>
/// <param name="Month">B179 L2: місяць зміни джерела (1…12); <c>null</c> — увесь рік <paramref name="Year"/>.</param>
/// <param name="Hop">
/// B179 L2: ланка ланцюжка джерел (0 — зміна людиною; споживач, що сам є джерелом, ставить наступну з +1); стеля —
/// <see cref="MaxHops"/>.
/// </param>
/// <param name="IncludeApproved">
/// B80 N5 (D-554, рішення людини 19.11): явне перекриття адміністратора — залежні перераховуються і ЗАТВЕРДЖЕНІ
/// (право <c>Calculation.RecalculateApprovedDependents</c> перевіряє ендпоінт). Окрема ціль черги
/// (<see cref="RegistryImpactRecalculationTarget.ForDirectSourceChange"/>): не зливається з постановкою без нього.
/// </param>
/// <param name="OverrideUserId">Хто ввімкнув перекриття.</param>
/// <param name="OverrideReason">Причина перекриття (обов'язкова, в журнал записів аркушів).</param>
/// <param name="AlsoRegistryDefIds">
/// ✎ SGF-flaring AC-3: ще довідники тієї ж правки (кейс + склад газу) — постановка «довідник × рік» (<see cref="IsSourceChange"/>)
/// бере ОБ'ЄДНАННЯ залежних документів усіх довідників, і кожен документ × період ставиться РАЗ (раніше — дві задачі на рік, і
/// документ, що читає обидва довідники, перераховувався двічі). <c>null</c>/порожньо — лише <paramref name="RegistryDefId"/>.
/// </param>
/// <param name="SourceTemplateId">
/// ✎ hse400-direct-ref P2 (DESIGN §3): шаблон-джерело, документ якого змінився — ключ споживачів у графі (пряме
/// посилання <c>DOCVALUE</c>). <c>null</c> — старі форми (перелік людини; FLERT — довідник × рік).
/// </param>
/// <param name="SourceProjectId">
/// ✎ hse400-direct-ref P2 (P-1130-HSE400-PROJ): проєкт документа-джерела — ребра лише прямого посилання будять споживачів
/// лише цього проєкту; <c>null</c> — усі проєкти (зміна налаштувань джерела, старі payload).
/// </param>
/// <param name="PersonEdit">integ-recalc-queue: the source changed by a person's edit (merging: either one).</param>
/// <param name="ApprovedDropped">
/// integ-recalc-self-heal: approved dependents were asked for, but the confirmation no longer holds, so they are left as they are;
/// the job tells the person (a target of its own: a merge would lose the message).
/// </param>
/// <param name="OverrideConfirmedAt">When the override was confirmed (<see cref="ApprovedRecalculationOverride.ConfirmedAt"/>).</param>
/// <param name="SettingsChanged">integ-recalc-queue: not a number but the state of the source changed (<see cref="CascadeOrigins"/>; merging: either one).</param>
public sealed record RegistryImpactRecalculationRequest(
    int RegistryDefId,
    IReadOnlyList<long> DocumentIds,
    string Reason,
    int? Year = null,
    int? Month = null,
    int Hop = 0,
    bool IncludeApproved = false,
    int? OverrideUserId = null,
    string? OverrideReason = null,
    IReadOnlyList<int>? AlsoRegistryDefIds = null,
    int? SourceTemplateId = null,
    int? SourceProjectId = null,
    bool PersonEdit = false,
    bool SettingsChanged = false,
    bool ApprovedDropped = false,
    DateTime? OverrideConfirmedAt = null)
{
    /// <summary>✎ SGF-flaring AC-3: усі довідники постановки — <see cref="RegistryDefId"/> і <see cref="AlsoRegistryDefIds"/>, без дублів.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<int> AllRegistryDefIds
        => [.. new[] { RegistryDefId }.Concat(AlsoRegistryDefIds ?? []).Where(id => id > 0).Distinct()];

    /// <summary>B179 L2: стеля ланцюжка «джерело → споживач-джерело → …» (як <c>CrossPeriodFanOut.MaxHops</c>).</summary>
    public const int MaxHops = 8;

    /// <summary>
    /// What the cascade of the consumers carries. A registry change counts as a setting: a running chain has read the entries of
    /// its scripts once for the whole claim.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public CascadeOrigins Origins
        => (PersonEdit ? CascadeOrigins.PersonEdit : CascadeOrigins.System)
           | (SettingsChanged || !IsSourceDocumentChange ? CascadeOrigins.SettingsChanged : CascadeOrigins.System);

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>Чи це постановка «залежні від документа-джерела за рік» (HSE400 3b), а не перелік людини.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsSourceChange => Year is > 0;

    /// <summary>
    /// B179 L2: змінився документ шаблону-джерела <see cref="SourceTemplateId"/> (споживачі — з графа).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsSourceDocumentChange => IsSourceChange && SourceTemplateId is > 0;

    /// <summary>Розбирає завдання черги: типізоване або JSON.</summary>
    /// <param name="payload">Завдання.</param>
    /// <returns>Завдання з ненульовим довідником і непорожнім переліком.</returns>
    public static RegistryImpactRecalculationRequest Parse(object? payload)
    {
        if (payload is RegistryImpactRecalculationRequest typed)
        {
            return Validate(typed);
        }

        var json = payload as string ?? JsonSerializer.Serialize(payload);
        var request = JsonSerializer.Deserialize<RegistryImpactRecalculationRequest>(json, Options)
                      ?? throw new InvalidOperationException(
                          "Завдання перерахунку зачеплених не розбирається: невідома форма payload.");

        return Validate(request);
    }

    // ⛔ Порожній перелік — не «усі зачеплені»: задача без адресатів мовчки не робила б нічого. Виняток — зміна
    // документа-джерела (HSE400 3b): там адресатів визначає рік, а не перелік.
    // ✎ hse400-direct-ref P2: зміна документа-джерела прямого посилання довідника не має (RegistryDefId = 0).
    private static RegistryImpactRecalculationRequest Validate(RegistryImpactRecalculationRequest request)
        => (request.RegistryDefId > 0 || request.IsSourceDocumentChange)
           && (request.DocumentIds is { Count: > 0 } || request.IsSourceChange)
            ? request
            : throw new InvalidOperationException(
                "Завдання перерахунку зачеплених не називає довідника чи документів: рахувати нічого.");
}

/// <summary>Ціль злиття завдань перерахунку зачеплених.</summary>
public static class RegistryImpactRecalculationTarget
{
    /// <summary>Ціль «довідник × набір документів».</summary>
    /// <param name="registryDefId">Довідник.</param>
    /// <param name="documentIds">Документи запуску.</param>
    /// <returns>Ключ цілі.</returns>
    /// <remarks>
    /// ⚠ У ключі — відбиток набору, а не самий довідник: злиття лишає payload ОСТАННЬОЇ постановки,
    /// і два запуски над різними підмножинами одного довідника втратили б перший. Однакові набори
    /// зливаються.
    /// </remarks>
    public static string Of(int registryDefId, IEnumerable<long> documentIds)
    {
        ArgumentNullException.ThrowIfNull(documentIds);

        var canonical = string.Join(',', documentIds.Distinct().Order().Select(i => i.ToString(CultureInfo.InvariantCulture)));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))[..12];

        return string.Create(CultureInfo.InvariantCulture, $"registry-impact-r{registryDefId}-{hash}");
    }

    /// <summary>Ціль «довідник × рік» для зміни документа-джерела (HSE400 3b).</summary>
    /// <param name="registryDefId">Довідник.</param>
    /// <param name="year">Рік періодів.</param>
    /// <returns>Ключ цілі.</returns>
    /// <remarks>
    /// ⚠ Набору документів у ключі немає: набір визначає задача під час ВИКОНАННЯ, тож payload однієї цілі однаковий,
    /// і повторні перерахунки джерела, поки задача чекає, дають одну задачу.
    /// </remarks>
    public static string ForYear(int registryDefId, int year)
        => string.Create(CultureInfo.InvariantCulture, $"registry-impact-r{registryDefId}-y{year}");

    /// <summary>
    /// ✎ SGF-flaring AC-3: ціль «кілька довідників однієї правки × рік» (кейс + склад газу). Один довідник — та сама ціль, що
    /// <see cref="ForYear(int, int)"/>; кілька — власний ключ із відсортованим набором, щоб злиття (payload ОСТАННЬОЇ постановки) не
    /// загубило довідник: постановка «лише кейс» лишається окремою ціллю.
    /// </summary>
    /// <param name="registryDefIds">Довідники правки.</param>
    /// <param name="year">Рік періодів.</param>
    /// <returns>Ключ цілі.</returns>
    public static string ForYear(IEnumerable<int> registryDefIds, int year)
    {
        ArgumentNullException.ThrowIfNull(registryDefIds);
        var ids = registryDefIds.Distinct().Order().ToList();
        return ids.Count == 1
            ? ForYear(ids[0], year)
            : string.Create(CultureInfo.InvariantCulture, $"registry-impact-r{string.Join('+', ids)}-y{year}");
    }

    /// <summary>
    /// ✎ hse400-direct-ref P2: ціль прямого посилання <c>DOCVALUE</c> — «шаблон-джерело × рік × місяць × проєкт документа».
    /// </summary>
    /// <remarks>
    /// ⛔ Коротка форма (<c>src-…</c>, <c>-appr</c>): у Quartz ціль лежить у <c>itg.JobProgress.JobId nvarchar(100)</c> разом із
    /// типом задачі й guid — довга форма з проєктом не вміщалась (500).
    /// </remarks>
    /// <param name="sourceTemplateId">Шаблон-джерело.</param>
    /// <param name="year">Рік.</param>
    /// <param name="month">Місяць; <c>null</c> — увесь рік.</param>
    /// <param name="sourceProjectId">Проєкт документа-джерела; <c>null</c> — усі.</param>
    /// <param name="includeApproved">Перекриття адміністратора («й затверджені»).</param>
    /// <param name="approvedDropped">The override was asked for and no longer holds (<see cref="RegistryImpactRecalculationRequest.ApprovedDropped"/>).</param>
    /// <returns>Ключ цілі.</returns>
    public static string ForDirectSourceChange(
        int sourceTemplateId, int year, int? month, int? sourceProjectId, bool includeApproved = false, bool approvedDropped = false)
        => string.Create(CultureInfo.InvariantCulture, $"src-t{sourceTemplateId}-y{year}")
           + (month is { } m ? string.Create(CultureInfo.InvariantCulture, $"-m{m}") : string.Empty)
           + (sourceProjectId is { } p ? string.Create(CultureInfo.InvariantCulture, $"-p{p}") : string.Empty)
           + (includeApproved ? "-appr" : approvedDropped ? "-noappr" : string.Empty);
}
