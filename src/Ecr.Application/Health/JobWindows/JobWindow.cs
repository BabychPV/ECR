// src/Ecr.Application/Health/JobWindows/JobWindow.cs
using System.Globalization;

namespace Ecr.Application.Health.JobWindows;

/// <summary>Як задача вживає свій час.</summary>
public enum JobWindowKind
{
    /// <summary>Вікно <c>HH:mm-HH:mm</c> (може переходити через північ): задача працює лише в ньому, тік — на початку й щогодини.</summary>
    Window,

    /// <summary>Щоденний запуск <c>HH:mm</c>.</summary>
    DailyAt,
}

/// <summary>Звідки взято чинне значення.</summary>
public enum JobWindowSource
{
    /// <summary>Задав адміністратор на екрані (<c>sys_ecr.SystemSetting</c>).</summary>
    System,

    /// <summary>Початкове значення з конфігурації процесу (<c>appsettings</c> / змінні служби).</summary>
    Configuration,

    /// <summary>Вбудоване в код (ключа немає або він недійсний).</summary>
    Default,
}

/// <summary>
/// ✎ integ-job-windows-screen (рішення людини 17.12): час фонової задачі — вікно <c>HH:mm-HH:mm</c> чи щоденний запуск
/// <c>HH:mm</c>, місцевий час сервера (тригери Quartz без поясу).
/// </summary>
/// <param name="Start">Початок (запуск).</param>
/// <param name="End">Кінець вікна; <c>null</c> — щоденний запуск без вікна.</param>
public readonly record struct JobWindow(TimeSpan Start, TimeSpan? End)
{
    /// <summary>Розбирає значення відповідно до виду задачі; недійсне — <c>null</c>.</summary>
    /// <param name="kind">Вид задачі.</param>
    /// <param name="text">Текст (<c>HH:mm-HH:mm</c> або <c>HH:mm</c>).</param>
    public static JobWindow? Parse(JobWindowKind kind, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var parts = text.Split('-', StringSplitOptions.TrimEntries);
        if (kind == JobWindowKind.DailyAt)
        {
            return parts.Length == 1 && Time(parts[0]) is { } at ? new JobWindow(at, null) : null;
        }

        if (parts.Length != 2 || Time(parts[0]) is not { } start || Time(parts[1]) is not { } end || start == end)
        {
            return null;
        }

        return new JobWindow(start, end);
    }

    private static TimeSpan? Time(string text)
        => text.Length == 5
           && TimeSpan.TryParseExact(text, @"hh\:mm", CultureInfo.InvariantCulture, out var value)
           && value < TimeSpan.FromDays(1)
            ? value
            : null;

    /// <summary>Тривалість вікна (через північ — з переходом); для щоденного запуску — нуль.</summary>
    public TimeSpan Length
        => End is not { } end ? TimeSpan.Zero : end > Start ? end - Start : end - Start + TimeSpan.FromDays(1);

    /// <summary>Текст у тій самій формі, що приймає <see cref="Parse"/>.</summary>
    public override string ToString()
        => End is { } end
            ? string.Create(CultureInfo.InvariantCulture, $"{Start:hh\\:mm}-{end:hh\\:mm}")
            : Start.ToString(@"hh\:mm", CultureInfo.InvariantCulture);

    /// <summary>
    /// Cron Quartz: щоденний запуск — один тік; вікно — тік на початку і далі щогодини, поки вікно триває (той самий вигляд,
    /// що <c>SupersededPurgeOptions.NightWindowCron</c>).
    /// </summary>
    public string Cron
    {
        get
        {
            if (End is null)
            {
                return string.Create(CultureInfo.InvariantCulture, $"0 {Start.Minutes} {Start.Hours} * * ?");
            }

            var hours = new List<int>();
            for (var offset = TimeSpan.Zero; offset < Length; offset += TimeSpan.FromHours(1))
            {
                hours.Add((Start + offset).Hours);
            }

            return string.Create(CultureInfo.InvariantCulture, $"0 {Start.Minutes} {string.Join(',', hours)} * * ?");
        }
    }

    /// <summary>Хвилини доби, які займає задача: вікно — увесь проміжок; щоденний запуск — одна хвилина старту.</summary>
    private IEnumerable<(int From, int To)> Spans()
    {
        var from = (int)Start.TotalMinutes;
        var length = End is null ? 1 : (int)Length.TotalMinutes;
        var to = from + length;
        if (to <= 1440)
        {
            yield return (from, to);
            yield break;
        }

        yield return (from, 1440);
        yield return (0, to - 1440);
    }

    /// <summary>Чи перетинає задача вікно <paramref name="other"/> (обидва — місцевий час, через північ теж).</summary>
    /// <param name="other">Інше вікно.</param>
    public bool Overlaps(JobWindow other)
        => Spans().Any(a => other.Spans().Any(b => a.From < b.To && b.From < a.To));

    /// <summary>Найближчий запуск після <paramref name="utcNow"/> (UTC), у поясі сервера <paramref name="zone"/>.</summary>
    /// <param name="utcNow">Тепер (UTC).</param>
    /// <param name="zone">Пояс сервера.</param>
    /// <remarks>Час у «дірці» переходу на літній — зсувається на годину вперед, як це робить Quartz.</remarks>
    public DateTime NextRunUtc(DateTime utcNow, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        utcNow = DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);
        var local = TimeZoneInfo.ConvertTimeFromUtc(utcNow, zone);
        for (var day = 0; day < 3; day++)
        {
            var candidate = DateTime.SpecifyKind(local.Date.AddDays(day) + Start, DateTimeKind.Unspecified);
            if (zone.IsInvalidTime(candidate))
            {
                candidate = candidate.AddHours(1);
            }

            var utc = zone.IsAmbiguousTime(candidate)
                ? DateTime.SpecifyKind(candidate - zone.GetAmbiguousTimeOffsets(candidate).Max(), DateTimeKind.Utc)
                : TimeZoneInfo.ConvertTimeToUtc(candidate, zone);
            if (utc > utcNow)
            {
                return utc;
            }
        }

        return utcNow.AddDays(1);
    }
}

/// <summary>Фонова задача, час якої задає адміністратор.</summary>
/// <param name="Code">Код задачі (той самий, що в журналі обслуговування <c>itg.MaintenanceRun</c>).</param>
/// <param name="Kind">Вид часу.</param>
/// <param name="ConfigKey">Ключ конфігурації початкового значення.</param>
/// <param name="DefaultValue">Вбудоване значення (ключа немає).</param>
public sealed record JobWindowDefinition(string Code, JobWindowKind Kind, string ConfigKey, string DefaultValue)
{
    /// <summary>Ключ рядка <c>sys_ecr.SystemSetting</c>.</summary>
    public string SettingKey => JobWindowCatalog.SettingKeyPrefix + Code;

    /// <summary>Ключ назви задачі в каталозі рядків.</summary>
    public string LabelKey => "jobWindows.job." + Code;

    /// <summary>Вбудоване значення, розібране.</summary>
    public JobWindow Default => JobWindow.Parse(Kind, DefaultValue) ?? throw new InvalidOperationException(Code);
}

/// <summary>Чинне значення задачі.</summary>
/// <param name="Definition">Задача.</param>
/// <param name="Window">Чинний час.</param>
/// <param name="Source">Звідки взято.</param>
/// <param name="ConfiguredValue">Початкове значення з конфігурації процесу (сирий текст; <c>null</c> — ключа немає).</param>
public sealed record EffectiveJobWindow(
    JobWindowDefinition Definition, JobWindow Window, JobWindowSource Source, string? ConfiguredValue)
{
    /// <summary>Ключ конфігурації задано, але не розібрано (діє вбудоване).</summary>
    public bool ConfiguredInvalid => !string.IsNullOrWhiteSpace(ConfiguredValue)
                                     && JobWindow.Parse(Definition.Kind, ConfiguredValue) is null;
}

/// <summary>
/// ✎ integ-job-windows-screen: перелік фонових задач із часовим вікном чи розкладом. ЄДИНЕ джерело переліку — і для
/// екрана (клієнт переліку не має), і для постановки розкладів (<c>IJobWindowRescheduler</c>).
/// </summary>
public static class JobWindowCatalog
{
    /// <summary>Префікс ключів <c>sys_ecr.SystemSetting</c>.</summary>
    public const string SettingKeyPrefix = "Jobs.Window.";

    /// <summary>Вбудований час нічних перевірок — колишній <c>RecurringScheduleService.NightlyCron</c> (02:15).</summary>
    public const string NightlyDefault = "02:15";

    /// <summary>Код нічного прибирання неактуальних прогонів (<c>SupersededResultsSweepJob.Code</c>).</summary>
    public const string SupersededSweepCode = "superseded-results-sweep";

    /// <summary>Усі задачі, у порядку показу.</summary>
    public static IReadOnlyList<JobWindowDefinition> All { get; } =
    [
        new(SupersededSweepCode, JobWindowKind.Window, "Calculations:SupersededPurge:NightWindow", "02:15-05:00"),
        new("consistency-check", JobWindowKind.DailyAt, "Jobs:Schedules:ConsistencyCheck", NightlyDefault),
        new("submission-snapshot-retention", JobWindowKind.DailyAt, "Jobs:Schedules:SubmissionSnapshotRetention", NightlyDefault),
        new("partition-check", JobWindowKind.DailyAt, "Jobs:Schedules:PartitionCheck", NightlyDefault),
        new("report-retention", JobWindowKind.DailyAt, "Jobs:Schedules:ReportRetention", NightlyDefault),
        new("report-dataset-range-check", JobWindowKind.DailyAt, "Jobs:Schedules:DatasetRangeCheck", NightlyDefault),
        new("orphan-scan", JobWindowKind.DailyAt, "Jobs:Schedules:OrphanScan", NightlyDefault),
    ];

    /// <summary>Задача за кодом; <c>null</c> — такої немає.</summary>
    /// <param name="code">Код.</param>
    public static JobWindowDefinition? Find(string? code)
        => All.FirstOrDefault(d => string.Equals(d.Code, code, StringComparison.Ordinal));

    /// <summary>
    /// Чинне значення: задане на екрані → початкове з конфігурації → вбудоване. Недійсне значення пропускається (діє
    /// наступне за порядком).
    /// </summary>
    /// <param name="definition">Задача.</param>
    /// <param name="systemValue">Значення з <c>sys_ecr.SystemSetting</c>.</param>
    /// <param name="configuredValue">Значення ключа конфігурації процесу.</param>
    public static EffectiveJobWindow Resolve(JobWindowDefinition definition, string? systemValue, string? configuredValue)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (JobWindow.Parse(definition.Kind, systemValue) is { } system)
        {
            return new EffectiveJobWindow(definition, system, JobWindowSource.System, configuredValue);
        }

        return JobWindow.Parse(definition.Kind, configuredValue) is { } configured
            ? new EffectiveJobWindow(definition, configured, JobWindowSource.Configuration, configuredValue)
            : new EffectiveJobWindow(definition, definition.Default, JobWindowSource.Default, configuredValue);
    }

}

/// <summary>Чинний перелік вікон викладки.</summary>
/// <param name="Windows">Вікна (за часом початку); порожньо — вікон викладки немає, попереджень теж.</param>
/// <param name="Source">Звідки взято (<see cref="JobWindowSource.Default"/> — ніде не задано: порожньо).</param>
/// <param name="ConfiguredValue">Значення ключа конфігурації процесу (сирий текст; <c>null</c> — ключа немає).</param>
public sealed record DeploymentWindowSet(IReadOnlyList<JobWindow> Windows, JobWindowSource Source, string? ConfiguredValue)
{
    /// <summary>Текст у тій самій формі, що приймає <see cref="DeploymentWindowList.Parse"/>.</summary>
    public string Value => DeploymentWindowList.Format(Windows);

    /// <summary>Вікна викладки, які перетинає час задачі <paramref name="window"/>.</summary>
    /// <param name="window">Час задачі.</param>
    public IReadOnlyList<JobWindow> Overlaps(JobWindow window) => Windows.Where(window.Overlaps).ToList();
}

/// <summary>
/// ✎ integ-job-windows-screen, огляд #1307 (HIGH): вікна викладки майданчика (коли служба може стояти) — ДАНІ, не код:
/// задає адміністратор на тому ж екрані (<c>sys_ecr.SystemSetting</c>, ключ <see cref="SettingKey"/>), початкове значення —
/// конфігурація <see cref="ConfigKey"/>; ніде не задано — вікон немає. Перетин задачі з вікном — попередження, не відмова.
/// </summary>
public static class DeploymentWindowList
{
    /// <summary>Ключ рядка <c>sys_ecr.SystemSetting</c> (поза префіксом <see cref="JobWindowCatalog.SettingKeyPrefix"/>).</summary>
    public const string SettingKey = "Jobs.DeploymentWindows";

    /// <summary>Ключ конфігурації початкового значення (рядок через кому або масив рядків).</summary>
    public const string ConfigKey = "Jobs:DeploymentWindows";

    /// <summary>Найбільше вікон у переліку.</summary>
    public const int MaxCount = 10;

    private static readonly char[] Separators = [',', ';', '\n', '\r'];

    /// <summary>
    /// Розбирає перелік <c>HH:mm-HH:mm</c> через кому (крапку з комою, новий рядок); порожній текст — порожній перелік.
    /// Недійсне вікно, однакові межі чи понад <see cref="MaxCount"/> вікон — <c>null</c>. Повтори прибираються, порядок — за
    /// початком.
    /// </summary>
    /// <param name="text">Текст.</param>
    public static IReadOnlyList<JobWindow>? Parse(string? text)
    {
        var parts = (text ?? string.Empty).Split(Separators, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var windows = new List<JobWindow>();
        foreach (var part in parts)
        {
            if (JobWindow.Parse(JobWindowKind.Window, part) is not { } window)
            {
                return null;
            }

            if (!windows.Contains(window))
            {
                windows.Add(window);
            }
        }

        return windows.Count > MaxCount ? null : windows.OrderBy(w => w.Start).ThenBy(w => w.End).ToList();
    }

    /// <summary>Текст переліку: вікна через «, ».</summary>
    /// <param name="windows">Вікна.</param>
    public static string Format(IEnumerable<JobWindow> windows) => string.Join(", ", windows.Select(w => w.ToString()));

    /// <summary>Чинний перелік: заданий на екрані (і порожній теж) → конфігурація → порожньо. Недійсне пропускається.</summary>
    /// <param name="systemValue">Значення з <c>sys_ecr.SystemSetting</c>; <c>null</c> — рядка немає.</param>
    /// <param name="configuredValue">Значення ключа конфігурації процесу.</param>
    public static DeploymentWindowSet Resolve(string? systemValue, string? configuredValue)
    {
        if (systemValue is not null && Parse(systemValue) is { } system)
        {
            return new DeploymentWindowSet(system, JobWindowSource.System, configuredValue);
        }

        return !string.IsNullOrWhiteSpace(configuredValue) && Parse(configuredValue) is { } configured
            ? new DeploymentWindowSet(configured, JobWindowSource.Configuration, configuredValue)
            : new DeploymentWindowSet([], JobWindowSource.Default, configuredValue);
    }
}
