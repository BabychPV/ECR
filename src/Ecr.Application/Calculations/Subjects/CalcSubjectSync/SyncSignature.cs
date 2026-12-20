// src/Ecr.Application/Calculations/Subjects/CalcSubjectSync/SyncSignature.cs
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Ecr.Application.Integration;
using Ecr.Application.Ports;

namespace Ecr.Application.Calculations.Subjects.CalcSubjectSync;

/// <summary>
/// ✎ integ-pi-sync-own-query: як синк читає запит потоку — власний запит чи типовий, перевизначення сервера, чи ділиться на
/// місяці (<see cref="SyncQueryBounds"/> — єдиний аналізатор) і чи фільтрує за <c>@Modified</c>. Рахується з конфігурації щоразу (чиста функція
/// тексту запиту й колонок — окремого збереженого поля немає), тож видно одразу після збереження потоку.
/// </summary>
/// <param name="OwnQuery">Власний запит потоку; <c>null</c> — типовий запит вʼюхи.</param>
/// <param name="RangeColumn">Колонка діапазону (потоку або типова адаптера).</param>
/// <param name="Overridden">Запит перевизначено налаштуваннями сервера (<c>Sql:CalcSubject:&lt;код&gt;</c>).</param>
/// <param name="MonthSafe">Запит ділиться на місяці без втрат: типовий запит або власний безпечної форми (<see cref="SyncQueryBounds.IsMonthSplittable"/>).</param>
/// <param name="FiltersByModified">Читання з водяним знаком повертає лише змінені рядки (типовий запит з колонкою зміни, власний — з <c>@Modified</c>; перевизначений — невідомо, вважається «так»).</param>
/// <param name="MissingModifiedFilter">Власний запит без <c>@Modified</c> при заданій колонці зміни — попередження.</param>
public sealed record StreamQueryMode(
    string? OwnQuery, string RangeColumn, bool Overridden, bool MonthSafe, bool FiltersByModified, bool MissingModifiedFilter)
{
    /// <summary>Причина «не ділиться» для перевизначеного запиту.</summary>
    public const string OverriddenReason = "overridden by server settings";

    /// <summary>Причина «не ділиться» для власного запиту небезпечної форми.</summary>
    public const string UnsafeReason =
        "each UNION branch needs exactly \"<range column> >= @PeriodStart AND <range column> < @PeriodEnd\" among its top-level WHERE conditions";

    /// <summary>Стан потоку: власний запит читається помісячно.</summary>
    public const string MonthlyNote = "source query is read month by month";

    /// <summary>Стан потоку: запит читається цілими інтервалами проєктів (далі — причина).</summary>
    public const string WholeNote = "source query is read in whole project intervals, not month by month";

    /// <summary>
    /// Стан потоку: власний запит, що читається цілими інтервалами, не фільтрує за <c>@Modified</c>. ✎ integ-pi-sync-live-load:
    /// помісячний запит читає місяць повністю і з <c>@Modified</c> (ID звірки — з того самого читання), тож для нього не показується.
    /// </summary>
    public const string MissingModifiedWarning =
        "warning: the source query has no @Modified filter although the stream has a modified column - it is read in whole project intervals, so every sync reads all rows of each interval";

    /// <summary>Синк читає джерело помісячно: типовий запит або ділимий власний, без перевизначення.</summary>
    public bool Splittable => !Overridden && MonthSafe;

    /// <summary>Чому запит не читається помісячно; <c>null</c> — читається.</summary>
    public string? NotSplittableReason => Overridden ? OverriddenReason : MonthSafe ? null : UnsafeReason;

    /// <summary>Режим читання з конфігурації потоку.</summary>
    /// <param name="sourceQuery">Збережений запит потоку (порожній — типовий запит вʼюхи).</param>
    /// <param name="rangeColumn">Колонка діапазону.</param>
    /// <param name="modifiedColumn">Колонка зміни.</param>
    /// <param name="overridden">Запит перевизначено налаштуваннями сервера.</param>
    public static StreamQueryMode Of(string? sourceQuery, string rangeColumn, string? modifiedColumn, bool overridden)
    {
        ArgumentNullException.ThrowIfNull(rangeColumn);
        var own = string.IsNullOrWhiteSpace(sourceQuery) ? null : sourceQuery;
        var hasModified = own is not null
                          && SqlTextScanner.Parameters(own).Any(p => string.Equals(p.Name, "Modified", StringComparison.OrdinalIgnoreCase));
        var withColumn = !string.IsNullOrWhiteSpace(modifiedColumn);
        return new StreamQueryMode(
            own,
            rangeColumn,
            overridden,
            own is null || SyncQueryBounds.IsMonthSplittable(own, rangeColumn),
            overridden || (own is null ? withColumn : hasModified),
            own is not null && !overridden && withColumn && !hasModified);
    }

    /// <summary>
    /// Примітки стану потоку, що випливають із конфігурації (видно одразу після збереження): режим читання власного чи
    /// перевизначеного запиту і попередження про <c>@Modified</c>. Типовий запит — без приміток.
    /// </summary>
    public IReadOnlyList<string> Notes()
    {
        var notes = new List<string>();
        if (Overridden || OwnQuery is not null)
        {
            notes.Add(Splittable ? MonthlyNote : string.Concat(WholeNote, " (", NotSplittableReason, ")"));
        }

        if (MissingModifiedFilter && !Splittable)
        {
            notes.Add(MissingModifiedWarning);
        }

        return notes;
    }

    /// <summary>Примітки конфігурації перед повідомленням останнього синку.</summary>
    /// <param name="message">Повідомлення стану синку.</param>
    public string? WithNotes(string? message)
    {
        var parts = Notes().ToList();
        if (!string.IsNullOrWhiteSpace(message))
        {
            parts.Add(message);
        }

        return parts.Count == 0 ? null : string.Join("; ", parts);
    }
}

/// <summary>Вхідні синку потоку, спільні для синку й стану потоку: режим читання, пояс драйвера, відбиток конфігурації.</summary>
/// <param name="Mode">Режим читання запиту.</param>
/// <param name="DriverZone">Пояс драйвера транспорту (час переводиться в UTC); <c>null</c> — транспорт часу не переводить.</param>
/// <param name="ConfigHash">Відбиток конфігурації (<see cref="SyncSignature.ConfigHash"/>).</param>
/// <param name="LegacyZone">
/// fx-pisql-timezone-utc: zone of pre-conversion time forms (<see cref="IExternalTableSource.LegacyDriverZone"/>); <c>null</c>
/// means <paramref name="DriverZone"/>.
/// </param>
public sealed record StreamSyncSetup(StreamQueryMode Mode, TimeZoneInfo? DriverZone, string ConfigHash, TimeZoneInfo? LegacyZone = null)
{
    /// <summary>Чистий підпис стану синку для діапазону.</summary>
    /// <param name="intervals">Обʼєднання інтервалів проєктів.</param>
    public string Signature(IEnumerable<SyncInterval> intervals) => SyncSignature.Build(intervals, DriverZone is not null, ConfigHash);
}

/// <summary>
/// ✎ integ-pi-sync-own-query (план «вікно проєкту» §4 п. 5): підпис стану синку — діапазон (<see cref="SyncRange.Signature"/>) +
/// мітка часу UTC транспорту (<see cref="CalcSubjectSyncHandler.UtcWatermarkMark"/>) + відбиток конфігурації потоку
/// (<see cref="ConfigMark"/>). Інший підпис — водяний знак не діє, синк читає діапазон повністю: так зміна запиту, колонок чи
/// розпакування перечитує потік сама.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Єдиний будівник для синку (<see cref="CalcSubjectSyncHandler"/>) і стану потоку (<see cref="CalcSubjectStreamService"/>):
/// раніше служба збирала підпис сама, без мітки UTC, і «діапазон змінився» було істиною завжди.</item>
/// <item>Хвіст незавершеного помісячного синку (<see cref="SyncProgress"/>: <c>progress=…;delta=…;</c>) дописується ПІСЛЯ
/// чистого підпису — відбиток лежить в основній частині й розбір хвоста не змінює.</item>
/// <item>Підпис, записаний до появи відбитка (без <see cref="ConfigMark"/>), просто не дорівнює новому: перший синк читає
/// повністю, один раз, без міграції.</item>
/// </list>
/// </remarks>
public static class SyncSignature
{
    /// <summary>Позначка відбитка конфігурації в підписі.</summary>
    public const string ConfigMark = "cfg=";

    private const char Separator = '\u001f';

    /// <summary>Чистий підпис: діапазон, мітка UTC, відбиток конфігурації.</summary>
    /// <param name="intervals">Обʼєднання інтервалів проєктів.</param>
    /// <param name="utcDriver">Транспорт переводить час драйвера в UTC.</param>
    /// <param name="configHash">Відбиток конфігурації.</param>
    public static string Build(IEnumerable<SyncInterval> intervals, bool utcDriver, string configHash)
    {
        ArgumentNullException.ThrowIfNull(configHash);
        return string.Concat(
            SyncRange.Signature(intervals), utcDriver ? CalcSubjectSyncHandler.UtcWatermarkMark : string.Empty, ConfigMark, configHash, ";");
    }

    /// <summary>Чи збережений підпис — чинний: чистий підпис або незавершений помісячний синк того самого підпису.</summary>
    /// <param name="stored">Підпис зі стану синку.</param>
    /// <param name="signature">Чистий підпис поточної конфігурації й діапазону.</param>
    public static bool IsCurrent(string? stored, string signature)
        => string.Equals(stored, signature, StringComparison.Ordinal) || SyncProgress.Parse(stored, signature) is not null;

    /// <summary>
    /// Відбиток конфігурації потоку: усе, від чого залежить, ЯКІ рядки й з якими ключами дає читання, — текст запиту (або вʼюха
    /// типового), відбиток перевизначення, колонки ключа, дати, діапазону, зміни й ID події, правило розпакування зі слотами.
    /// Назва, розклад, правила методології й дозволу, колонки вигляду, звʼязки з проєктами сюди не входять (діапазон — окремо).
    /// </summary>
    /// <param name="config">Конфігурація потоку.</param>
    /// <param name="rangeColumn">Чинна колонка діапазону.</param>
    /// <param name="overrideStamp">Відбиток перевизначеного запиту; <c>null</c> — не перевизначено.</param>
    public static string ConfigHash(CalcSubjectStreamConfig config, string rangeColumn, string? overrideStamp)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(rangeColumn);
        var subject = config.Subject;
        var stream = config.Stream;
        var text = new StringBuilder();
        void Part(string name, string? value) => text.Append(name).Append('=').Append(value ?? "\u0000").Append(Separator);

        Part("query", string.IsNullOrWhiteSpace(subject.SourceQuery) ? null : subject.SourceQuery.Trim());
        Part("view", config.ViewName);
        Part("override", overrideStamp);
        Part("key", string.Join(';', subject.KeyColumns));
        Part("date", subject.DateColumn);
        Part("range", rangeColumn);
        Part("modified", stream.ModifiedColumn);
        Part("id", stream.EventIdColumn);
        Part("unpack", stream.UnpackKind.ToString());
        Part("pattern", stream.UnpackColumnPattern);
        Part("separator", stream.UnpackSeparator);
        Part("drop", stream.UnpackDropWithoutSeparator ? "1" : "0");
        Part("keySlots", stream.UnpackKeySlots);
        foreach (var slot in config.Slots.OrderBy(s => s.Ordinal))
        {
            Part("slot", string.Create(CultureInfo.InvariantCulture, $"{slot.Ordinal}:{slot.Name}:{slot.DataType}"));
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..20].ToLowerInvariant();
    }

    /// <summary>Вхідні синку з конфігурації й адаптерів транспорту потоку (адаптера немає — типові: без перевизначення й поясу).</summary>
    /// <param name="config">Конфігурація потоку.</param>
    /// <param name="tables">Адаптери таблиць.</param>
    /// <param name="eventIds">Адаптери запиту вʼюхи.</param>
    /// <param name="ct">Скасування.</param>
    public static async Task<StreamSyncSetup> ForAsync(
        CalcSubjectStreamConfig config, IEnumerable<IExternalTableSource> tables, IEnumerable<IExternalEventIdSource> eventIds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentNullException.ThrowIfNull(eventIds);
        var subject = config.Subject;
        var idSource = eventIds.FirstOrDefault(t => t.Transport == subject.Transport);
        var rangeColumn = config.Stream.RangeColumn ?? idSource?.DefaultRangeColumn ?? string.Empty;
        var stamp = idSource is null
            ? null
            : await idSource.QueryOverrideStampAsync(subject.DataSourceId, RunCalcSubjectHandler.QueryKeyPrefix + subject.Code, ct).ConfigureAwait(false);
        var table = tables.FirstOrDefault(t => t.Transport == subject.Transport);
        return new StreamSyncSetup(
            StreamQueryMode.Of(subject.SourceQuery, rangeColumn, config.Stream.ModifiedColumn, stamp is not null),
            table?.DriverZone,
            ConfigHash(config, rangeColumn, stamp),
            table?.LegacyDriverZone);
    }
}
