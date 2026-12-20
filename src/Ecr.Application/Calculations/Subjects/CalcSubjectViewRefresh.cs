// src/Ecr.Application/Calculations/Subjects/CalcSubjectViewRefresh.cs
using Ecr.Application.Ports;
using Microsoft.Extensions.Logging;

namespace Ecr.Application.Calculations.Subjects;

/// <summary>
/// ✎ calc-pi-2b (AC-4): перегенерація <c>rpt.cs_&lt;Code&gt;</c> після збереження конфігурації потоку (і на старті — усі).
/// </summary>
/// <remarks>
/// ⛔ Збій генерації НЕ відкочує збережену конфігурацію (SSRS-шар другорядний, як і вʼюхи шаблонів — рішення координатора
/// 30.09): він іде в журнал, а ланцюг потоку показує крок «Звітна вʼюха» без вʼюхи. Повтор — наступне збереження, старт
/// застосунку чи <c>EXEC rpt.usp_GenerateCalcSubjectViews</c>.
/// </remarks>
public sealed partial class CalcSubjectViewRefresh(ICalcSubjectViewGenerator generator, ILogger<CalcSubjectViewRefresh>? logger = null)
{
    /// <summary>Перегенеровує вʼюху потоку; <c>null</c> — усіх.</summary>
    /// <param name="calcSubjectId">Потік.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Результат процедури; збій — один рядок <c>Failed</c>.</returns>
    public async Task<IReadOnlyList<CalcSubjectViewResult>> RefreshAsync(int? calcSubjectId, CancellationToken ct)
    {
        try
        {
            var results = await generator.GenerateAsync(calcSubjectId, ct).ConfigureAwait(false);
            if (logger is not null)
            {
                foreach (var r in results.Where(r => r.Action is "Warning" or "Failed"))
                {
                    LogNotCurrent(logger, r.ViewName, r.Action, r.Message);
                }
            }

            return results;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (logger is not null)
            {
                LogFailed(logger, calcSubjectId, ex);
            }

            return [new CalcSubjectViewResult(calcSubjectId, string.Empty, "Failed", ex.Message)];
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Stream view rpt.{ViewName}: {Action} - {Reason}. Retry by saving the stream, starting the application or EXEC rpt.usp_GenerateCalcSubjectViews.")]
    private static partial void LogNotCurrent(ILogger logger, string viewName, string action, string? reason);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Stream views rpt.cs_* (stream {CalcSubjectId}) not regenerated. Retry by saving the stream, starting the application or EXEC rpt.usp_GenerateCalcSubjectViews.")]
    private static partial void LogFailed(ILogger logger, int? calcSubjectId, Exception error);
}
