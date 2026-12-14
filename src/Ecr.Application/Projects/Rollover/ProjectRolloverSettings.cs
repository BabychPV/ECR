// src/Ecr.Application/Projects/Rollover/ProjectRolloverSettings.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;

namespace Ecr.Application.Projects.Rollover;

/// <summary>Системні типові переходу року (§8.1).</summary>
/// <param name="Enabled">Завдання створює чернетки саме.</param>
/// <param name="LeadDays">За скільки днів до кінця року проєкту створюється чернетка (N).</param>
/// <param name="ReminderDays">За скільки днів до 1 січня нагадати про неактивовану чернетку (K).</param>
public sealed record ProjectRolloverDefaults(bool Enabled, int LeadDays, int ReminderDays);

/// <summary>
/// ✎ project-window (етап 5b, §8.1): системні налаштування переходу року в <c>sys_ecr.SystemSetting</c>. Рядка немає або
/// значення зіпсоване — типове з коду (як <see cref="ProjectWindowSettings"/>).
/// </summary>
/// <remarks>
/// ⚠ Рішення людини 13.12: <see cref="EnabledKey"/> типово УВІМКНЕНО — свідомий виняток із правила «без змін у день
/// викочування» (чернетка нічого не змінює для користувачів до активації).
/// </remarks>
public static class ProjectRolloverSettings
{
    /// <summary>Перемикач завдання (1/0); типово увімкнено.</summary>
    public const string EnabledKey = "Projects.Rollover.Enabled";

    /// <summary>Випередження створення чернетки, днів.</summary>
    public const string LeadDaysKey = "Projects.Rollover.LeadDays";

    /// <summary>Випередження нагадування, днів.</summary>
    public const string ReminderDaysKey = "Projects.Rollover.ReminderDays";

    /// <summary>Типове N.</summary>
    public const int DefaultLeadDays = 60;

    /// <summary>Типове K.</summary>
    public const int DefaultReminderDays = 14;

    /// <summary>Нижня межа N і K.</summary>
    public const int MinDays = 1;

    /// <summary>Верхня межа N і K — та сама, що в колонки проєкту (<c>CK_Project_RolloverLeadDays</c>).</summary>
    public const int MaxDays = Project.MaxRolloverLeadDays;

    /// <summary>Розбирає число днів; поза межами чи не число — <paramref name="fallback"/>.</summary>
    /// <param name="raw">Значення з БД.</param>
    /// <param name="fallback">Типове.</param>
    public static int ParseDays(string? raw, int fallback)
        => int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var days) && days is >= MinDays and <= MaxDays
            ? days
            : fallback;

    /// <summary>Чи в межах.</summary>
    /// <param name="days">Число днів.</param>
    public static bool InRange(int days) => days is >= MinDays and <= MaxDays;

    /// <summary>Читає типові (без кешу: завдання раз на годину, екран — рідко).</summary>
    /// <param name="store">Сховище системних налаштувань.</param>
    /// <param name="ct">Скасування.</param>
    public static async Task<ProjectRolloverDefaults> ReadAsync(IProjectWindowStore store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        return new ProjectRolloverDefaults(
            ProjectWindowSettings.ParseFlag(await store.ReadSettingAsync(EnabledKey, ct).ConfigureAwait(false)),
            ParseDays(await store.ReadSettingAsync(LeadDaysKey, ct).ConfigureAwait(false), DefaultLeadDays),
            ParseDays(await store.ReadSettingAsync(ReminderDaysKey, ct).ConfigureAwait(false), DefaultReminderDays));
    }
}
