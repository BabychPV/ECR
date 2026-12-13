namespace Ecr.Application.Ports;

/// <summary>
/// ✎ recalc-window (план «вікно проєкту» 12.12, §6 п. 7): реєстрація нічного перерахунку ОДНОГО проєкту — у момент
/// активації, а не лише на старті сервера.
/// </summary>
/// <remarks>
/// ⛔ Доти тригер нічного перерахунку ставився тільки на старті застосунку для проєктів, активних на ту мить
/// (<c>NightlyRecalculationScheduling.ScheduleAsync</c>): проєкт, активований пізніше, лишався без нічного перерахунку
/// до наступного перезапуску служби. Реалізація — в <c>Ecr.Api</c> (вона знає налаштування розкладу); вимкнений
/// розклад (<c>Jobs:NightlyRecalculation:Enabled = false</c>) нічого не ставить.
/// </remarks>
public interface INightlyRecalculationRegistrar
{
    /// <summary>Ставить (ідемпотентно) нічний тригер перерахунку проєкту.</summary>
    /// <param name="projectId">Щойно активований проєкт.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns><c>true</c> — тригер поставлено; <c>false</c> — нічний перерахунок вимкнено налаштуванням.</returns>
    public Task<bool> RegisterAsync(int projectId, CancellationToken ct);
}
