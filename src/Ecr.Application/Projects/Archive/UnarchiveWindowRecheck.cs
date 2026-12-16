using Ecr.Application.Ports;

namespace Ecr.Application.Projects.Archive;

/// <summary>✎ restore-tails: нічне повернення продовжило вікно (П9).</summary>
/// <param name="RequestedOffsetDays">Зміщення, яке людина просила (<c>null</c> — «як у системі»).</param>
/// <param name="OffsetDays">Зміщення, яке поставлено замість нього (найменше, з яким вікно триває до <paramref name="MinEndsAtUtc"/>).</param>
/// <param name="MinEndsAtUtc">Межа П9: момент повернення + 7 днів.</param>
public sealed record UnarchiveWindowExtension(int? RequestedOffsetDays, int OffsetDays, DateTime MinEndsAtUtc);

/// <summary>
/// ✎ restore-tails (П9, нічна перевірка): кнопка перевіряє «нове вікно ≥ сьогодні + 7 днів» у день запиту, а рік повертається
/// пізніше — тієї ночі чи кількома ночами згодом (відкладення). Якщо запитане вікно на момент повернення вже закінчувалось би
/// раніше за момент повернення + 7 днів, зміщення продовжується мінімально: останній день вікна — день повернення + 7.
/// </summary>
/// <remarks>Чиста функція: системне типове передає викликач (раз на прогін), вікно рахує <see cref="IProjectWindowResolver"/>.</remarks>
public static class UnarchiveWindowRecheck
{
    /// <summary>Зміщення, з яким проєкт повертається в роботу в момент <paramref name="restoreAtUtc"/>.</summary>
    /// <param name="project">Поля проєкту (власне зміщення ігнорується — береться <paramref name="requestedOffsetDays"/>).</param>
    /// <param name="requestedOffsetDays">Зміщення із запиту; <c>null</c> — «як у системі».</param>
    /// <param name="systemDefaultOffsetDays">Системне типове зміщення.</param>
    /// <param name="restoreAtUtc">Момент повернення (UTC).</param>
    /// <param name="resolver">Резолвер; <c>null</c> — <see cref="ProjectWindowResolver.Instance"/>.</param>
    /// <returns><c>null</c> — запитане вікно досить довге, лишається як є; інакше — продовження.</returns>
    public static UnarchiveWindowExtension? Decide(
        ProjectWindowFacts project, int? requestedOffsetDays, int systemDefaultOffsetDays, DateTime restoreAtUtc,
        IProjectWindowResolver? resolver = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        var resolve = resolver.OrDefault();
        var min = restoreAtUtc + ProjectUnarchiving.MinWindowAhead;
        var requested = resolve.Resolve(project with { WindowOffsetDays = requestedOffsetDays }, systemDefaultOffsetDays);
        if (requested.EndsAtUtc >= min)
        {
            return null;
        }

        // Нижня межа пошуку: кінець вікна — опівніч після останнього дня в поясі майданчика, а дата поясу відстає від дати UTC
        // щонайбільше на добу; далі — крок на день, доки вікно не дотягне до межі (найменше таке зміщення).
        var offset = Math.Max(
            requested.OffsetDays + 1,
            DateOnly.FromDateTime(min).DayNumber - project.PeriodEnd.DayNumber - 2);
        offset = Math.Max(offset, ProjectWindowSettings.MinOffsetDays);
        while (offset < ProjectWindowSettings.MaxOffsetDays
               && resolve.Resolve(project with { WindowOffsetDays = offset }, systemDefaultOffsetDays).EndsAtUtc < min)
        {
            offset++;
        }

        return new UnarchiveWindowExtension(requestedOffsetDays, Math.Min(offset, ProjectWindowSettings.MaxOffsetDays), min);
    }
}
