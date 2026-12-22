// src/Ecr.Application/Calculations/Subjects/CalcSubjectInputStamp.cs
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Ecr.Application.Ports;

namespace Ecr.Application.Calculations.Subjects;

/// <summary>
/// Запис довідника для штампа входів: ЕФЕКТИВНЕ вікно чинності і відбиток даних (сховище рахує їх з <c>dic.*</c>).
/// </summary>
/// <param name="EntryId">Запис.</param>
/// <param name="RegistryDefId">Довідник.</param>
/// <param name="Code">Код запису.</param>
/// <param name="IsActive">Активний.</param>
/// <param name="IsDeleted">Видалений (м'яко).</param>
/// <param name="ParentEntryId">Батько композиції.</param>
/// <param name="From">
/// Перший чинний день: <c>ValidFrom</c> запису, звужений вікном батька й вікнами записів, на які посилаються поля ПЕРВИННОГО
/// ключа довідника (рядок складу з ключем «кейс + компонент» — частина версії-кейсу); <c>null</c> — від початку.
/// </param>
/// <param name="To">Перший НЕчинний день (так само звужений); <c>null</c> — без обмеження.</param>
/// <param name="ValueCount">Скільки значень полів має запис.</param>
/// <param name="ValueTicks">
/// Сума моментів системної історії значень (мс; кожна правка значення піднімає момент свого рядка) — зміна будь-якого значення
/// змінює суму.
/// </param>
public sealed record CalcSubjectRegistryEntryFact(
    long EntryId,
    int RegistryDefId,
    string Code,
    bool IsActive,
    bool IsDeleted,
    long? ParentEntryId,
    DateOnly? From,
    DateOnly? To,
    long ValueCount,
    long ValueTicks)
{
    /// <summary>
    /// ✎ огляд #1111 №1: остання зміна запису, його значень, батька чи записів первинного ключа (момент системної історії, UTC);
    /// <c>null</c> — невідомо. Лише для періодів зі штампом старого формату: «змінено після прогону?».
    /// </summary>
    public DateTime? LastChangedAt { get; init; }
}

/// <summary>Документ шаблону-джерела проєкту суб'єкта за рік (те, що читає <c>DOCVALUE</c>).</summary>
/// <param name="TemplateCode">Код шаблону-джерела.</param>
/// <param name="Year">Рік.</param>
/// <param name="Data">Значення; <c>null</c> — документа в проєкті за рік немає.</param>
public sealed record CalcSubjectSourceDocumentFact(string TemplateCode, int Year, SourceDocumentData? Data)
{
    /// <summary>✎ огляд #1111 №1: остання зміна документа за рік (UTC); <c>null</c> — невідомо. Лише для штампів старого формату.</summary>
    public DateTime? LastChangedAt { get; init; }

    /// <summary>
    /// ✎ fx-calc-subject-approve-trigger (AC-1): затверджені частини документа (місяць, частина, момент;
    /// <see cref="ISourceDocumentValues.ApprovedPartsAsync"/>); <c>null</c> — невідомо (як «нічого не затверджено»).
    /// </summary>
    public IReadOnlyList<SourceApprovedPart>? ApprovedParts { get; init; }
}

/// <summary>✎ fx-calc-subject-approve-trigger: що робити з періодом, порівнявши записаний штамп із поточним.</summary>
public enum CalcSubjectStampVerdict
{
    /// <summary>Входи ті самі (або лише стало менше затвердженого — повернення в роботу без правки): нічого.</summary>
    Same,

    /// <summary>Значення змінились або джерело місяця затвердили після прогону: період застарів.</summary>
    Stale,

    /// <summary>Штамп попереднього формату (<c>s2</c>) з тими самими значеннями: новий штамп — вихідна точка без перерахунку.</summary>
    Baseline,

    /// <summary>Штамп без префікса (до штампів входів) чи порожній: склад невідомий, вирішує «змінено після прогону?».</summary>
    Legacy,

    /// <summary>
    /// fx-methodology-substance-registry-use: the named inputs are the same, but the stamp is older than the record of the implicitly used
    /// registries (<see cref="CalcSubjectInputStamp.ImplicitUsesPrefix"/>): "did such a registry change after the run?" decides.
    /// </summary>
    ImplicitUsesUnknown,
}

/// <summary>
/// ✎ calc-pi-2b (item 7): рядок довідкового потоку для штампа входів (те, що читає <c>STREAMVALUE</c>).
/// </summary>
/// <param name="StreamCode">Код потоку.</param>
/// <param name="RowKey">Ключ рядка.</param>
/// <param name="Time">Час рядка для as-of читання: <c>RowDate ?? SourceTime</c>.</param>
/// <param name="SourceTime">Час події.</param>
/// <param name="ValuesHash">Хеш значень рядка (синк).</param>
/// <param name="SyncedAt">Коли рядок записано синком (UTC) — для штампів старого формату.</param>
public sealed record CalcSubjectReferenceRowFact(
    string StreamCode, string RowKey, DateTime Time, DateTime SourceTime, string ValuesHash, DateTime SyncedAt);

/// <summary>
/// ✎ fx-calc-subject-recalc-triggers: штамп ВХОДІВ розрахунку-суб'єкта за ПЕРІОД — відбиток того, що прогін цього місяця може
/// прочитати: записів довідників (ребра <c>cfg.RegistryUse</c> і <c>REG*</c> скрипта), чинних хоч день у місяці, і значень
/// документів-джерел (<c>DOCVALUE</c>) за цей місяць.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>AC-3: запис потрапляє в штамп місяця лише коли його ефективне вікно перетинає місяць, і саме вікно — обрізане межами
/// місяця. Нова версія складу з 1 травня (старий кейс закрито травнем) не змінює штампів січня–квітня: там вікно старого кейсу
/// обрізане так само, як до правки.</item>
/// <item>AC-2: значення документа-джерела — лише місяця періоду, лише ті, що бачить <c>DOCVALUE</c> (стан джерела «лише
/// затверджене» читач уже врахував) — правка чи затвердження іншого місяця штампа не змінює.</item>
/// <item>✎ fx-calc-subject-approve-trigger (AC-1, огляди координатора й #1115): формат <see cref="Prefix"/> + 12 шістнадцяткових
/// символів «найпізніше затвердження частин документів-джерел місяця» (мс від 2020-01-01 UTC; колонка datetime2(3)) + 4 символи
/// «скільки частин затверджено» + 46 символів SHA-256 значень (64 — довжина колонки). Частина значень — ті самі перші 46 символів
/// SHA, що в штампі попереднього формату <see cref="PreviousPrefix"/> (+62 символи SHA тих самих входів). Тому штамп <c>s2</c>
/// порівнюється за значеннями: ті самі — вихідна точка без перерахунку (викатка не перераховує все; затвердження між останнім
/// прогоном s2 і викаткою поглинає вихідна точка — свідомий компроміс), інші — справжня зміна (<see cref="Compare"/>). Штамп без
/// префікса — до штампів входів: склад невідомий.</item>
/// <item>AC-0/AC-3: застарілим робить кожне НОВЕ затвердження: найпізніший момент пізніший, ніж під час прогону (повторне
/// затвердження після повернення; «затвердили B, повернули A» — без погашення), або той самий момент і частин більше (друга
/// частина в ту саму мілісекунду; затвердження без моменту). Дубль події — той самий штамп; лише повернення (частин менше, нового
/// моменту немає) — нічого. Хешу набору немає навмисно: пара «момент + кількість» вирішує всі випадки, а короткий хеш лише
/// додавав би колізії. Правка значень — зміна значень, як завжди.</item>
/// </list>
/// </remarks>
public static class CalcSubjectInputStamp
{
    /// <summary>Префікс штампа входів (третій формат: значення + затверджені частини).</summary>
    public const string Prefix = "s3";

    /// <summary>
    /// fx-methodology-substance-registry-use: prefix of a stamp that also covers registries the subject's methodologies use without
    /// naming them (their substances). Same layout as <see cref="Prefix"/>, but the 46 symbols of the values are two halves: the first 23
    /// of the hash <see cref="Prefix"/> has, then 23 of the hash of the implicitly used registries. So a stamp of the previous format is
    /// still compared by its named inputs, and only the new part is judged by time.
    /// </summary>
    public const string ImplicitUsesPrefix = "s4";

    /// <summary>Префікс попереднього формату (лише значення; fx-calc-subject-recalc-triggers, #1111).</summary>
    public const string PreviousPrefix = "s2";

    private const int ValuesLength = 46;

    private const int NamedLength = ValuesLength / 2;

    private const int LatestLength = 12;

    private const int CountLength = 4;

    private const int ApprovalLength = LatestLength + CountLength;

    private static readonly DateTime Epoch = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Чи штамп поточного формату.</summary>
    /// <param name="stamp">Штамп періоду.</param>
    public static bool IsCurrentFormat(string? stamp)
        => stamp is { Length: 64 }
           && (stamp.StartsWith(Prefix, StringComparison.Ordinal) || stamp.StartsWith(ImplicitUsesPrefix, StringComparison.Ordinal));

    /// <summary>
    /// ✎ fx-calc-subject-approve-trigger: вердикт за записаним штампом періоду і поточним (<see cref="Compute"/>).
    /// </summary>
    /// <param name="stored">Штамп, на якому період пораховано.</param>
    /// <param name="current">Поточний штамп.</param>
    /// <returns>Що робити з періодом.</returns>
    public static CalcSubjectStampVerdict Compare(string? stored, string current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (string.Equals(stored, current, StringComparison.Ordinal))
        {
            return CalcSubjectStampVerdict.Same;
        }

        var storedValues = ValuesPart(stored);
        var currentValues = ValuesPart(current);

        // Only one of the stamps covers the implicit uses: compare the half both have.
        var widened = storedValues is not null && !CoversImplicitUses(stored) && CoversImplicitUses(current);
        var narrowed = CoversImplicitUses(stored) && !CoversImplicitUses(current);
        if (widened || narrowed)
        {
            (storedValues, currentValues) = (storedValues?[..NamedLength], currentValues?[..NamedLength]);
        }

        if (storedValues is null || currentValues is null)
        {
            return CalcSubjectStampVerdict.Legacy;
        }

        if (!string.Equals(storedValues, currentValues, StringComparison.Ordinal))
        {
            return CalcSubjectStampVerdict.Stale;
        }

        if (!IsCurrentFormat(stored))
        {
            return widened ? CalcSubjectStampVerdict.ImplicitUsesUnknown : CalcSubjectStampVerdict.Baseline;
        }

        // Нове затвердження — пізніший момент або той самий момент і більше частин; лише повернення (менше, без нового моменту) — нічого.
        var (currentLatest, currentCount) = (Hex(current, 2, LatestLength), Hex(current, 2 + LatestLength, CountLength));
        var (storedLatest, storedCount) = (Hex(stored!, 2, LatestLength), Hex(stored!, 2 + LatestLength, CountLength));
        if (currentLatest > storedLatest || (currentLatest == storedLatest && currentCount > storedCount))
        {
            return CalcSubjectStampVerdict.Stale;
        }

        // Widened: the stored stamp says nothing about the implicitly used registries - the caller asks by time ("did an input change
        // after the run"), so the upgrade does not recalculate every open month. Narrowed: the current stamp becomes the baseline.
        return widened ? CalcSubjectStampVerdict.ImplicitUsesUnknown
            : narrowed ? CalcSubjectStampVerdict.Baseline
            : CalcSubjectStampVerdict.Same;
    }

    /// <summary>
    /// The stamp of a period whose implicitly used registries changed after its run: the same named inputs, the implicit half blank, so
    /// <see cref="Compare"/> says <see cref="CalcSubjectStampVerdict.Stale"/> until the period is calculated again.
    /// </summary>
    /// <param name="current">Current stamp with <see cref="ImplicitUsesPrefix"/>.</param>
    public static string WithChangedImplicitUses(string current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return current[..^NamedLength] + new string('0', NamedLength);
    }

    private static bool CoversImplicitUses(string? stamp)
        => stamp is { Length: 64 } && stamp.StartsWith(ImplicitUsesPrefix, StringComparison.Ordinal);

    /// <summary>Частина значень штампа (46 символів); <c>null</c> — штамп невідомого формату.</summary>
    private static string? ValuesPart(string? stamp)
        => IsCurrentFormat(stamp) ? stamp![(2 + ApprovalLength)..]
            : stamp is { Length: 64 } && stamp.StartsWith(PreviousPrefix, StringComparison.Ordinal) ? stamp[2..(2 + ValuesLength)]
            : null;

    private static long Hex(string stamp, int start, int length)
        => long.TryParse(stamp.AsSpan(start, length), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var n) ? n : 0;

    /// <summary>Рахує штамп періоду.</summary>
    /// <param name="periodKey">Період РРРРММ.</param>
    /// <param name="registryDefIds">Довідники, які читає будь-яка версія методологій суб'єкта.</param>
    /// <param name="entries">Записи цих довідників (з ефективними вікнами).</param>
    /// <param name="sources">Документи-джерела проєкту суб'єкта за рік періоду.</param>
    /// <param name="references">
    /// ✎ calc-pi-2b (item 7): рядки довідкових потоків (<c>STREAMVALUE</c>); у штамп ідуть ті, чий час раніший за перший день
    /// наступного місяця (as-of читання прогону бачить саме їх). Порожньо / <c>null</c> — штамп такий самий, як без потоків.
    /// </param>
    /// <param name="implicitRegistryIds">Those of <paramref name="registryDefIds"/> that are used without being named: <see cref="ImplicitUsesPrefix"/>.</param>
    /// <returns>Штамп (64 символи).</returns>
    public static string Compute(
        int periodKey,
        IEnumerable<int> registryDefIds,
        IEnumerable<CalcSubjectRegistryEntryFact> entries,
        IEnumerable<CalcSubjectSourceDocumentFact> sources,
        IEnumerable<CalcSubjectReferenceRowFact>? references = null,
        IReadOnlyCollection<int>? implicitRegistryIds = null)
    {
        ArgumentNullException.ThrowIfNull(registryDefIds);
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(sources);

        var start = new DateOnly(periodKey / 100, periodKey % 100, 1);
        var end = start.AddMonths(1);
        var month = periodKey % 100;
        var year = periodKey / 100;

        var unnamed = (implicitRegistryIds ?? []).ToHashSet();
        var (registries, facts) = (registryDefIds.Distinct().Order().ToList(), entries.ToList());
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendRegistries(hash, registries.Where(id => !unnamed.Contains(id)), facts.Where(e => !unnamed.Contains(e.RegistryDefId)), start, end);

        foreach (var source in sources
                     .Where(s => s.Year == year)
                     .OrderBy(s => s.TemplateCode, StringComparer.OrdinalIgnoreCase))
        {
            Append(hash, "d" + source.TemplateCode.ToUpperInvariant() + ":");
            if (source.Data is null)
            {
                Append(hash, "none;");
                continue;
            }

            foreach (var value in source.Data.Values
                         .Where(v => v.Month == month)
                         .Select(v => (Table: v.Table.ToUpperInvariant(), Row: v.Row.ToUpperInvariant(), v.Value))
                         .OrderBy(v => v.Table, StringComparer.Ordinal)
                         .ThenBy(v => v.Row, StringComparer.Ordinal))
            {
                Append(hash, string.Create(CultureInfo.InvariantCulture, $"{value.Table}|{value.Row}|{Normalize(value.Value)};"));
            }
        }

        var until = end.ToDateTime(TimeOnly.MinValue);
        foreach (var row in (references ?? [])
                     .Where(r => r.Time < until)
                     .OrderBy(r => r.StreamCode, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(r => r.RowKey, StringComparer.Ordinal))
        {
            Append(hash, string.Create(
                CultureInfo.InvariantCulture,
                $"s{row.StreamCode.ToUpperInvariant()}|{row.RowKey}|{row.Time:O}|{row.SourceTime:O}|{row.ValuesHash};"));
        }

        // ✎ fx-calc-subject-approve-trigger (AC-1): затверджені частини документів-джерел МІСЯЦЯ періоду — поза хешем значень,
        // щоб штамп s2 лишався порівнюваним за значеннями (Compare): найпізніший момент (мс) + кількість частин.
        var parts = sources
            .Where(s => s.Year == year && s.Data is not null)
            .SelectMany(s => (s.ApprovedParts ?? []).Where(p => p.Month == month))
            .ToList();
        var latest = parts.Count == 0
            ? 0L
            : parts.Max(p => p.ApprovedAt is { } at ? Math.Max(0L, (long)(at - Epoch).TotalMilliseconds) : 0L);
        var values = Convert.ToHexStringLower(hash.GetHashAndReset())[..ValuesLength];
        if (unnamed.Count > 0)
        {
            AppendRegistries(hash, registries.Where(unnamed.Contains), facts.Where(e => unnamed.Contains(e.RegistryDefId)), start, end);
            values = values[..NamedLength] + Convert.ToHexStringLower(hash.GetHashAndReset())[..NamedLength];
        }

        return (unnamed.Count > 0 ? ImplicitUsesPrefix : Prefix)
               + Math.Min(latest, 0xFFFFFFFFFFFFL).ToString("x12", CultureInfo.InvariantCulture)
               + Math.Min(parts.Count, 0xFFFF).ToString("x4", CultureInfo.InvariantCulture)
               + values;
    }

    /// <summary>Registries and their entries in effect for at least a day of the month, with the window clipped to it.</summary>
    private static void AppendRegistries(
        IncrementalHash hash, IEnumerable<int> registryDefIds, IEnumerable<CalcSubjectRegistryEntryFact> entries, DateOnly start, DateOnly end)
    {
        foreach (var id in registryDefIds)
        {
            Append(hash, string.Create(CultureInfo.InvariantCulture, $"r{id};"));
        }

        foreach (var e in entries.OrderBy(e => e.RegistryDefId).ThenBy(e => e.EntryId))
        {
            if ((e.From is { } from && from >= end) || (e.To is { } to && to <= start))
            {
                continue;
            }

            var clipFrom = e.From is { } f && f > start ? Iso(f) : "-";
            var clipTo = e.To is { } t && t < end ? Iso(t) : "-";
            Append(hash, string.Create(
                CultureInfo.InvariantCulture,
                $"e{e.EntryId}|{e.RegistryDefId}|{e.Code}|{(e.IsActive ? 1 : 0)}{(e.IsDeleted ? 1 : 0)}|{e.ParentEntryId}|{clipFrom}|{clipTo}|{e.ValueCount}|{e.ValueTicks};"));
        }
    }

    /// <summary>
    /// ✎ огляд #1111 №1: остання зміна входів, які читає прогін періоду, — записів, чинних хоч день у місяці (те саме вікно, що
    /// й у <see cref="Compute"/>), і документів-джерел року (рівень року: момент зміни місяця документ не зберігає — обережніше).
    /// Для періоду зі штампом старого формату: зміна пізніша за прогін — період застарів, а не «вихідна точка».
    /// </summary>
    /// <param name="periodKey">Період РРРРММ.</param>
    /// <param name="entries">Записи довідників.</param>
    /// <param name="sources">Документи-джерела.</param>
    /// <param name="references">✎ calc-pi-2b: рядки довідкових потоків (час синку рядків до кінця місяця).</param>
    /// <returns>Момент (UTC); <c>null</c> — жодного відомого моменту.</returns>
    public static DateTime? LastChange(
        int periodKey,
        IEnumerable<CalcSubjectRegistryEntryFact> entries,
        IEnumerable<CalcSubjectSourceDocumentFact> sources,
        IEnumerable<CalcSubjectReferenceRowFact>? references = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(sources);

        var start = new DateOnly(periodKey / 100, periodKey % 100, 1);
        var end = start.AddMonths(1);
        DateTime? last = null;
        foreach (var e in entries)
        {
            if ((e.From is { } from && from >= end) || (e.To is { } to && to <= start))
            {
                continue;
            }

            last = Later(last, e.LastChangedAt);
        }

        foreach (var source in sources.Where(s => s.Year == periodKey / 100))
        {
            last = Later(last, source.LastChangedAt);
        }

        var until = end.ToDateTime(TimeOnly.MinValue);
        foreach (var row in (references ?? []).Where(r => r.Time < until))
        {
            last = Later(last, row.SyncedAt);
        }

        return last;
    }

    private static DateTime? Later(DateTime? a, DateTime? b) => a is null ? b : b is null ? a : (a > b ? a : b);

    private static void Append(IncrementalHash hash, string text) => hash.AppendData(Encoding.UTF8.GetBytes(text));

    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Те саме число — той самий текст (<c>1.50</c> і <c>1.5</c>): масштаб decimal у штамп не йде.</summary>
    private static string Normalize(decimal value)
        => (value / 1.000000000000000000000000000000000m).ToString(CultureInfo.InvariantCulture);
}
