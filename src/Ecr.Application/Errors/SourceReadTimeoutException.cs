// src/Ecr.Application/Errors/SourceReadTimeoutException.cs
namespace Ecr.Application.Errors;

/// <summary>
/// ✎ integ-pi-sync-own-query-months: шматок синку потоку не прочитано за тайм-аут шматка і після одного повтору.
/// </summary>
/// <remarks>
/// ⛔ Окремий тип, щоб фонова задача синку НЕ повторювалась (<c>JobRetryPolicy</c>): скасування в нас не зупиняє вже запущені
/// запити на боці AF/PIFD (live b66: після скасування 7 важких запитів працювали ще 12 хв), тож кожен повтор усього потоку
/// (30 + 60 + 120 с) накопичував би нові. Повтор шматка — рівно один, у самому синку; далі — наступний запуск за розкладом
/// чи кнопкою, з першого незаписаного шматка. Код — той самий <c>ECR-INT-0503</c>, текст — власний продукту.
/// </remarks>
/// <param name="errorCode">Код помилки.</param>
/// <param name="message">Текст без тексту джерела.</param>
/// <param name="details">Подробиці.</param>
public sealed class SourceReadTimeoutException(string errorCode, string message, IReadOnlyDictionary<string, object?>? details = null)
    : EcrException(errorCode, message, details);
