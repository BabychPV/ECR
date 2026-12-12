using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Units.Dto;

/// <summary>Одиниця вимірювання.</summary>
/// <remarks>
/// <paramref name="DimensionCode"/> обов'язковий у відповіді: без розмірності
/// клієнт не може перевірити нічого. Саме вона визначає, що конверсія
/// можлива, — і що «маса ↔ об'єм» конверсією <b>не є</b> (ФВ-16.5,
/// <c>D-75</c>): це контекстний коефіцієнт, який живе в константах
/// методології, а не в <c>uom.Conversion</c>.
/// </remarks>
/// <param name="Id">Ідентифікатор.</param>
/// <param name="Code">Код одиниці.</param>
/// <param name="Symbol">Символ для UI.</param>
/// <param name="NameL10n">Назва мовами каталогу.</param>
/// <param name="DimensionCode">Розмірність: маса, об'єм, час, енергія тощо.</param>
/// <param name="IsBase">Чи є базовою одиницею своєї розмірності.</param>
public sealed record UnitDto(
    int Id,
    string Code,
    string Symbol,
    LocalizedText NameL10n,
    string DimensionCode,
    bool IsBase);
