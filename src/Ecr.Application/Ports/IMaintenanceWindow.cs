// src/Ecr.Application/Ports/IMaintenanceWindow.cs
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ project-window етап 7, порція 2 (P3): вікно обслуговування нічного перенесення року в архів (§10.3) — стан у
/// <c>sys_ecr.SystemSetting</c> (<see cref="MaintenanceWindowSettings.Key"/>).
/// </summary>
/// <remarks>
/// ⛔ Під час <see cref="MaintenanceWindowState.Paused"/> фонові задачі не стартують (ворота <c>QuartzJobAdapter</c> і
/// <c>JobWorker</c>): процедура перенесення бере Sch-M на партицію року, і перерахунок/збір посеред неї або чекали б, або
/// писали б у рік, що саме переїжджає. Винятки — <see cref="RunsDuringMaintenanceAttribute"/>.
/// <para>
/// ⛔ Стан із минулим <see cref="MaintenanceWindowStatus.ExpiresAtUtc"/> — те саме, що його немає (ризик 5 плану): падіння
/// процесу посеред перенесення не лишає систему на паузі назавжди.
/// </para>
/// </remarks>
public interface IMaintenanceWindow
{
    /// <summary>
    /// Чинний стан вікна; <c>null</c> — вікна немає (рядка немає, рядок не читається або стан прострочено). Значення з
    /// коротким кешем на вузол (~5 с), прострочення звіряється з годинником на КОЖНОМУ читанні.
    /// </summary>
    /// <param name="ct">Токен скасування.</param>
    public ValueTask<MaintenanceWindowStatus?> ReadAsync(CancellationToken ct);

    /// <summary>Скидає кеш вузла (після запису стану на цьому вузлі — диригент перенесення).</summary>
    public void Invalidate();
}

/// <summary>Стан вікна обслуговування.</summary>
public enum MaintenanceWindowState
{
    /// <summary>Оголошено (лист, банер); задачі ще працюють.</summary>
    Announced,

    /// <summary>Пауза: фонові задачі поза переліком винятків не стартують.</summary>
    Paused,
}

/// <summary>Стан вікна обслуговування.</summary>
/// <param name="State">Оголошено чи пауза.</param>
/// <param name="Year">Рік, що переноситься.</param>
/// <param name="StartsAtUtc">Початок паузи (оголошений чи фактичний).</param>
/// <param name="ExpiresAtUtc">Після цього моменту стан не діє (старт + 4 год 30 хв).</param>
public sealed record MaintenanceWindowStatus(
    MaintenanceWindowState State, int Year, DateTime StartsAtUtc, DateTime ExpiresAtUtc)
{
    /// <summary>Чи стан прострочено на <paramref name="utcNow"/>.</summary>
    /// <param name="utcNow">Зараз (UTC).</param>
    public bool IsExpiredAt(DateTime utcNow) => utcNow >= ExpiresAtUtc;

    /// <summary>Чи задачі на паузі на <paramref name="utcNow"/>: стан <see cref="MaintenanceWindowState.Paused"/> і не прострочений.</summary>
    /// <param name="utcNow">Зараз (UTC).</param>
    /// <remarks>
    /// ⚠ <see cref="StartsAtUtc"/> паузу не відкладає: диригент пише <c>Paused</c> саме тоді, коли зупиняє задачі, і
    /// розбіжність годинників вузлів не повинна давати вузлу «ще не пауза».
    /// </remarks>
    public bool IsPausedAt(DateTime utcNow) => State == MaintenanceWindowState.Paused && !IsExpiredAt(utcNow);
}

/// <summary>
/// Задача виконується і під час паузи вікна обслуговування (білий список, П3/§10.3): сам диригент перенесення,
/// <c>ArchiveJob</c>, <c>OutboxFlushJob</c>, <c>PartitionCheckJob</c>.
/// </summary>
/// <remarks>
/// ⛔ Білий, а не чорний список: нова задача, про яку ніхто не подумав, на паузі СТОЇТЬ — пропущений виняток коштує
/// затримку до кінця вікна, а пропущена зупинка — запис у рік посеред перенесення. Атрибут ставиться на КОНКРЕТНИЙ клас
/// задачі (ворота дивляться на тип, резолвлений з DI).
/// </remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = true, AllowMultiple = false)]
public sealed class RunsDuringMaintenanceAttribute : Attribute;

/// <summary>Правила паузи вікна обслуговування, спільні для Quartz і черги в базі.</summary>
public static class MaintenancePause
{
    /// <summary>
    /// Як часто задача, що натрапила на паузу, перевіряє її знову (Quartz): кінець вікна невідомий наперед — диригент
    /// знімає стан, щойно перенесення завершено, — тож чекати до <see cref="MaintenanceWindowStatus.ExpiresAtUtc"/> означало б
    /// годинами тримати роботу, якій уже нічого не заважає.
    /// </summary>
    public static readonly TimeSpan RecheckDelay = TimeSpan.FromMinutes(1);

    /// <summary>Найкоротша затримка повторної перевірки (стан от-от прострочиться).</summary>
    public static readonly TimeSpan MinRecheckDelay = TimeSpan.FromSeconds(1);

    /// <summary>Чи задача <paramref name="jobType"/> виконується й на паузі (<see cref="RunsDuringMaintenanceAttribute"/>).</summary>
    /// <param name="jobType">Конкретний тип задачі.</param>
    public static bool IsExempt(Type jobType)
    {
        ArgumentNullException.ThrowIfNull(jobType);

        return Attribute.IsDefined(jobType, typeof(RunsDuringMaintenanceAttribute), inherit: true);
    }

    /// <summary>
    /// Затримка до повторної перевірки: <see cref="RecheckDelay"/>, але не пізніше прострочення стану.
    /// </summary>
    /// <param name="status">Стан паузи.</param>
    /// <param name="utcNow">Зараз (UTC).</param>
    public static TimeSpan RecheckAfter(MaintenanceWindowStatus status, DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(status);

        var untilExpiry = status.ExpiresAtUtc - utcNow;
        var delay = untilExpiry < RecheckDelay ? untilExpiry : RecheckDelay;

        return delay < MinRecheckDelay ? MinRecheckDelay : delay;
    }
}

/// <summary>Формат значення <see cref="Key"/> у <c>sys_ecr.SystemSetting</c> (JSON без DDL).</summary>
/// <remarks>
/// Приклад: <c>{"state":"Paused","year":2025,"startsAtUtc":"2026-12-16T04:00:00Z","expiresAtUtc":"2026-12-16T08:30:00Z"}</c>.
/// Нечитабельне значення = вікна немає: зіпсований руками рядок не зупиняє систему.
/// </remarks>
public static class MaintenanceWindowSettings
{
    /// <summary>Ключ у <c>sys_ecr.SystemSetting</c>.</summary>
    public const string Key = "Maintenance.ArchiveTransfer";

    /// <summary>Від старту паузи до прострочення стану (§10.3: старт + 4 год 30 хв).</summary>
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromHours(4.5);

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Сире значення → стан; <c>null</c> — немає або не читається.</summary>
    /// <param name="raw">Значення рядка; <c>null</c> — рядка немає.</param>
    public static MaintenanceWindowStatus? Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            var dto = JsonSerializer.Deserialize<Dto>(raw, Options);
            if (dto?.State is not { } state || !Enum.IsDefined(state) || dto.Year is not { } year
                || dto.StartsAtUtc is not { } starts || dto.ExpiresAtUtc is not { } expires)
            {
                return null;
            }

            return new MaintenanceWindowStatus(state, year, ToUtc(starts), ToUtc(expires));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Стан → значення рядка.</summary>
    /// <param name="status">Стан.</param>
    public static string Format(MaintenanceWindowStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);

        return JsonSerializer.Serialize(
            new Dto
            {
                State = status.State,
                Year = status.Year,
                StartsAtUtc = new DateTimeOffset(DateTime.SpecifyKind(status.StartsAtUtc, DateTimeKind.Utc)),
                ExpiresAtUtc = new DateTimeOffset(DateTime.SpecifyKind(status.ExpiresAtUtc, DateTimeKind.Utc)),
            },
            Options);
    }

    private static DateTime ToUtc(DateTimeOffset value) => value.UtcDateTime;

    private sealed class Dto
    {
        public MaintenanceWindowState? State { get; set; }

        public int? Year { get; set; }

        public DateTimeOffset? StartsAtUtc { get; set; }

        public DateTimeOffset? ExpiresAtUtc { get; set; }
    }
}
