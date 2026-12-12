// src/Ecr.Application/Periods/ReopenDeadlineLimit.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Domain.Entities.Documents;

namespace Ecr.Application.Periods;

/// <summary>
/// ✎ Аудит BL-5: найдальший строк, на який людина відкриває закритий період (<see cref="ReopenPeriodHandler"/>) чи місяць
/// для документа (<see cref="OpenDocumentPeriodReopenHandler"/>).
/// </summary>
/// <remarks>
/// ⛔ Доти приймався будь-який майбутній момент (аж до 9999 року): «тимчасове» відкриття закритого періоду ставало
/// постійним, і пізні правки йшли без кінця. Стеля — та сама, що й строк передачі (<see cref="EditAssignment.MaxLifetimeDays"/>,
/// 366 діб): найдовше тимчасове право на правку, яке система вже визнає.
/// ⚠ Лише для ЛЮДСЬКОГО відкриття. Системне відкриття року (<c>PeriodStateJob</c>, D-204) іде доменним
/// <c>Period.Reopen</c> до кінця вікна року, яке задає політика проєкту, — тому межа тут, в обробниках, а не в домені.
/// </remarks>
public static class ReopenDeadlineLimit
{
    /// <summary>Найбільший строк відкриття від поточного моменту, діб.</summary>
    public const int MaxDays = EditAssignment.MaxLifetimeDays;

    /// <summary>Ключ відмови: строк відкриття далі за межу.</summary>
    public const string MessageKey = "err.ECR-PRD-0422.reopenUntilTooFar";

    /// <summary>Відмовляє 422 <c>ECR-PRD-0422</c>, якщо <paramref name="until"/> далі за <see cref="MaxDays"/> діб від <paramref name="utcNow"/>.</summary>
    /// <param name="until">Строк відкриття (як прийшов: <c>Local</c> переводиться в UTC, <c>Unspecified</c> читається як UTC — так само, як у домені).</param>
    /// <param name="utcNow">Поточний момент, UTC.</param>
    /// <exception cref="BusinessRuleException">Строк далі за межу.</exception>
    public static void Ensure(DateTime until, DateTime utcNow)
    {
        var deadline = until.Kind == DateTimeKind.Local ? until.ToUniversalTime() : until;
        if (deadline <= utcNow.AddDays(MaxDays))
        {
            return;
        }

        throw new BusinessRuleException(
            "ECR-PRD-0422",
            $"Строк відкриття {deadline:O} далі ніж через {MaxDays} діб від поточного моменту.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = MessageKey,
                ["maxDays"] = MaxDays.ToString(CultureInfo.InvariantCulture),
            });
    }
}
