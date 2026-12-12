// src/Ecr.Infrastructure/Jobs/QuartzJobQueuePosition.cs
using Ecr.Application.Ports;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ perf-phase2 (людина 08.12: «Додай»): місце задачі перерахунку в черзі в режимі <c>Jobs:Queue:Mode=Quartz</c> — з черги
/// чекаючих глобальної стелі перерахунків (<see cref="QuartzJobTypeLimiter.RecalcWaitingPosition"/>), тієї самої, що вирішує,
/// хто наступним візьме місце. Без запиту до бази.
/// </summary>
/// <remarks>
/// ⚠ Задача, що вже раз не вмістилася в стелю (чергу заповнює перша відмова) — її місце в черзі стелі; інакше задача за
/// раніше поставленими перерахунками свого документа (<see cref="QuartzDocumentFifo.EarlierCount"/>) — їх число + 1; голова
/// FIFO документа, що ще не пробувала, чи виконується — без місця (рядок «у черзі» без числа, як і раніше). Орієнтовного старту немає: у Quartz немає
/// журналу тривалості кроків, з якого черга в базі його рахує (<see cref="DbJobQueuePosition"/>).
/// ⚠ Черга — у процесі, що виконує задачі Quartz (Api): інший процес її не бачить і відповідає <c>null</c>.
/// </remarks>
/// <param name="limiter">Межі задач Quartz (синглтон процесу); <c>null</c> — меж немає, місця теж.</param>
public sealed class QuartzJobQueuePosition(QuartzJobTypeLimiter? limiter = null) : IJobQueuePosition
{
    /// <inheritdoc />
    public Task<JobQueuePosition?> GetAsync(string jobId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);

        // Спершу глобальна стеля (чекаючі по черзі), далі — задача, що стоїть за раніше поставленими перерахунками свого ж
        // документа (FIFO документа): попереду рівно вони.
        var position = limiter?.RecalcWaitingPosition(jobId)
            ?? (QuartzDocumentFifo.EarlierCount(jobId) is > 0 and var earlier ? earlier + 1 : null);
        return Task.FromResult(position is { } value ? new JobQueuePosition(value, null) : null);
    }
}
