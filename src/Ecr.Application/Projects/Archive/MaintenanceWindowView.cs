using Ecr.Application.Ports;

namespace Ecr.Application.Projects.Archive;

/// <summary>
/// ✎ project-window етап 7, порція 2 (P7b): чинне вікно обслуговування нічного перенесення для банера всім користувачам.
/// </summary>
/// <param name="Window">Стан; <c>null</c> — вікна немає (рядка немає, не читається або прострочено).</param>
public sealed record MaintenanceWindowView(MaintenanceWindowNotice? Window)
{
    /// <summary>Вікна немає.</summary>
    public static readonly MaintenanceWindowView None = new((MaintenanceWindowNotice?)null);

    /// <summary>Стан порту → відповідь (лише несекретні поля: стан, рік, межі часу).</summary>
    /// <param name="status">Чинний стан; <c>null</c> — вікна немає.</param>
    public static MaintenanceWindowView From(MaintenanceWindowStatus? status)
        => status is null
            ? None
            : new MaintenanceWindowView(new MaintenanceWindowNotice(
                status.State, status.Year, status.StartsAtUtc, status.ExpiresAtUtc));
}

/// <summary>Вікно обслуговування для банера.</summary>
/// <param name="State"><c>Announced</c> — оголошено (старт о <paramref name="StartsAtUtc"/>); <c>Paused</c> — перенесення йде, задачі стоять.</param>
/// <param name="Year">Рік, що переноситься в архів.</param>
/// <param name="StartsAtUtc">Початок паузи (UTC).</param>
/// <param name="ExpiresAtUtc">Після цього моменту стан не діє (UTC).</param>
public sealed record MaintenanceWindowNotice(
    MaintenanceWindowState State, int Year, DateTime StartsAtUtc, DateTime ExpiresAtUtc);
