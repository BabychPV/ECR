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
    /// ✎ fx-calc-subject-approve-trigger (AC-1): місяць → скільки частин документа затверджено
    /// (<see cref="ISourceDocumentValues.ApprovedPartsAsync"/>); <c>null</c> — невідомо (як «нічого не затверджено»).
    /// </summary>
    public IReadOnlyDictionary<int, int>? ApprovedParts { get; init; }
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
/// <item>✎ fx-calc-subject-approve-trigger (AC-1): формат <see cref="Prefix"/> + 2 шістнадцяткові символи «скільки частин
/// документів-джерел затверджено в місяці» (0..255) + 60 символів SHA-256 значень (64 — довжина колонки). Частина значень — ті
/// самі перші 60 символів, що в штампі попереднього формату <see cref="PreviousPrefix"/> (+62 символи SHA тих самих входів).
/// Тому штамп <c>s2</c> порівнюється за значеннями: ті самі — вихідна точка без перерахунку (викатка не перераховує все), інші —
/// справжня зміна (<see cref="Compare"/>). Штамп без префікса — до штампів входів: склад невідомий.</item>
/// <item>AC-0/AC-3: затвердження — монотонна частина: застарілим робить лише БІЛЬШЕ затверджених частин, ніж на момент прогону.
/// Повернення в роботу без правки (менше) — нічого; повторне затвердження без змін повертає ту саму кількість — теж нічого
/// (другого перерахунку немає). Правка значень під час повернення — зміна значень, як завжди.</item>
/// </list>
/// </remarks>
public static class CalcSubjectInputStamp
{
    /// <summary>Префікс штампа входів (третій формат: значення + затверджені частини).</summary>
    public const string Prefix = "s3";

    /// <summary>Префікс попереднього формату (лише значення; fx-calc-subject-recalc-triggers, #1111).</summary>
    public const string PreviousPrefix = "s2";

    private const int ValuesLength = 60;

    /// <summary>Чи штамп поточного формату.</summary>
    /// <param name="stamp">Штамп періоду.</param>
    public static bool IsCurrentFormat(string? stamp)
        => stamp is { Length: 64 } && stamp.StartsWith(Prefix, StringComparison.Ordinal);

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
            return CalcSubjectStampVerdict.Baseline;
        }

        return ApprovedParts(current) > ApprovedParts(stored!) ? CalcSubjectStampVerdict.Stale : CalcSubjectStampVerdict.Same;
    }

    /// <summary>Частина значень штампа (60 символів); <c>null</c> — штамп невідомого формату.</summary>
    private static string? ValuesPart(string? stamp)
        => IsCurrentFormat(stamp) ? stamp![4..]
            : stamp is { Length: 64 } && stamp.StartsWith(PreviousPrefix, StringComparison.Ordinal) ? stamp[2..(2 + ValuesLength)]
            : null;

    private static int ApprovedParts(string stamp)
        => int.TryParse(stamp.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var n) ? n : 0;

    /// <summary>Рахує штамп періоду.</summary>
    /// <param name="periodKey">Період РРРРММ.</param>
    /// <param name="registryDefIds">Довідники, які читає будь-яка версія методологій суб'єкта.</param>
    /// <param name="entries">Записи цих довідників (з ефективними вікнами).</param>
    /// <param name="sources">Документи-джерела проєкту суб'єкта за рік періоду.</param>
    /// <param name="references">
    /// ✎ calc-pi-2b (item 7): рядки довідкових потоків (<c>STREAMVALUE</c>); у штамп ідуть ті, чий час раніший за перший день
    /// наступного місяця (as-of читання прогону бачить саме їх). Порожньо / <c>null</c> — штамп такий самий, як без потоків.
    /// </param>
    /// <returns>Штамп (64 символи).</returns>
    public static string Compute(
        int periodKey,
        IEnumerable<int> registryDefIds,
        IEnumerable<CalcSubjectRegistryEntryFact> entries,
        IEnumerable<CalcSubjectSourceDocumentFact> sources,
        IEnumerable<CalcSubjectReferenceRowFact>? references = null)
    {
        ArgumentNullException.ThrowIfNull(registryDefIds);
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(sources);

        var start = new DateOnly(periodKey / 100, periodKey % 100, 1);
        var end = start.AddMonths(1);
        var month = periodKey % 100;
        var year = periodKey / 100;

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var id in registryDefIds.Distinct().Order())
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
        // щоб штамп s2 лишався порівнюваним за значеннями, а затвердження — монотонним (Compare).
        var approved = sources
            .Where(s => s.Year == year && s.Data is not null)
            .Sum(s => s.ApprovedParts?.GetValueOrDefault(month) ?? 0);
        return Prefix
               + Math.Clamp(approved, 0, 255).ToString("x2", CultureInfo.InvariantCulture)
               + Convert.ToHexStringLower(hash.GetHashAndReset())[..ValuesLength];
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
