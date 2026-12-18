namespace Ecr.Application.Ports;

/// <summary>
/// Піднімає таймаут SQL-команд поточного scope (контексту БД) до стелі перерахунку
/// (<c>Database:RecalcCommandTimeoutSeconds</c>).
/// </summary>
/// <remarks>
/// ⛔ Чому порт, а не лише рядок у <c>RecalculationJob</c>: паралельні гілки оркестратора пишуть результати
/// у власних scope/<c>EcrDbContext</c> (Q-249), і таймаут задачі їх не торкається. Оркестратор (проєкт
/// <c>Ecr.Calculations</c> не бачить EF) викликає порт у кожному своєму scope. Глобальний
/// <c>Database:CommandTimeoutSeconds</c> (60) лишається для решти запитів застосунку.
/// </remarks>
public interface IRecalcCommandTimeout
{
    /// <summary>Виставляє таймаут команд контексту поточного scope.</summary>
    public void Apply();

    /// <summary>
    /// ✎ CALC-ENGINE-PERF 18.12 (крок 7): відкриває з'єднання контексту поточного scope і тримає його до кінця області — одне
    /// з'єднання на всі команди задачі чи гілки перерахунку замість узяти/повернути в пул на кожну. Окремо від
    /// <see cref="Apply"/>: таймаут — налаштування без звернення до сервера, утримання — звернення. Типово нічого не робить
    /// (підставні реалізації тестів).
    /// </summary>
    public void HoldConnection()
    {
    }
}
