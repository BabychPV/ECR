// src/Ecr.Application/Calculations/FormulaEngineAuthoring.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Domain.Errors;

namespace Ecr.Application.Calculations;

/// <summary>
/// Чи дозволено ЗАВОДИТИ нові версії формульного рушія: порожня чернетка <c>Formulas</c>, клон формульної версії,
/// публікація формульної версії й нове правило рядків формульної чернетки.
/// </summary>
/// <remarks>
/// ✎ 24.11, рішення людини: «має бути тільки наш новий редакор» (P-1124-1); ✎ 17.12 (integ-ms-formulas-api-retire):
/// формульний авторинг виведено остаточно — ключа конфігурації, що повертав би його, більше немає; продукт реєструє
/// <see cref="Off"/> безумовно (<c>Program.cs</c>), і всі входи відповідають <c>ECR-CALC-0422</c>
/// (<c>err.ECR-CALC-0422.formulaEngineRetired</c>). Дій формульного авторингу (формули, константи, категорії, правило
/// категорії, виходи, імпорт пакета AF) на сервері немає. Наявні формульні версії читаються й рахують далі —
/// рантайм формульного рушія цим не вимикається.
/// <para>
/// ⚠ Обробники приймають політику необов'язковим параметром: <c>null</c> — дозволено (пряме конструювання в модульних
/// тестах рантайму й перевірок формул на заготовках у пам'яті). DI продукту реєструє <see cref="Off"/> завжди, і
/// <c>FormulaEngineAuthoringApiTests</c> це доводить.
/// </para>
/// </remarks>
/// <param name="Enabled">Чи дозволено заводити формульні версії.</param>
public sealed record FormulaEngineAuthoring(bool Enabled)
{
    /// <summary>Продуктова політика: формульний авторинг виведено.</summary>
    public static readonly FormulaEngineAuthoring Off = new(false);

    /// <summary>Ключ повідомлення відмови.</summary>
    public const string RetiredMessageKey = "err.ECR-CALC-0422.formulaEngineRetired";

    /// <summary>Чи дозволено: <c>null</c> (пряме конструювання обробника) — так.</summary>
    /// <param name="policy">Політика з DI.</param>
    /// <returns><c>true</c>, якщо формульну версію можна заводити.</returns>
    public static bool Allows(FormulaEngineAuthoring? policy) => policy?.Enabled ?? true;

    /// <summary>Відмова «формульний рушій виведено».</summary>
    /// <param name="action">Що просили: <c>create</c>, <c>clone</c>, <c>publish</c>, <c>rule</c>.</param>
    /// <param name="version">Номер версії, якщо є.</param>
    /// <returns>Виняток для кидка.</returns>
    public static BusinessRuleException Retired(string action, string? version)
        => new(
            ErrorCodes.MethodologyInvalid,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Формульний рушій виведено з авторингу ({action}{(version is null ? string.Empty : " " + version)}): нові версії методологій — лише скрипт."),
            new Dictionary<string, object?>
            {
                ["messageKey"] = RetiredMessageKey,
                ["action"] = action,
                ["version"] = version ?? string.Empty,
            });
}
