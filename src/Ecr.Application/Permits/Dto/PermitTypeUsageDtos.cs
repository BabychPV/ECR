// src/Ecr.Application/Permits/Dto/PermitTypeUsageDtos.cs
namespace Ecr.Application.Permits.Dto;

/// <summary>Скільки даних лежить у ОПУБЛІКОВАНІЙ таблиці типу дозволу (Permits, PM-03b2).</summary>
/// <param name="Code">Код таблиці в межах типу.</param>
/// <param name="RowCount">Скільки живих рядків у цій таблиці в усіх дозволах типу.</param>
public sealed record PermitTypeTableUsageDto(string Code, int RowCount);

/// <summary>
/// Використання типу дозволу даними: скільки дозволів (екземплярів) і скільки рядків у кожній опублікованій таблиці.
/// Лише кількості - жодних значень чи ідентифікаторів записів.
/// </summary>
/// <param name="InstanceCount">Скільки живих дозволів цього типу (чернетки теж: їхні дані втратилися б так само).</param>
/// <param name="Tables">Опубліковані таблиці з кількістю рядків; таблиць, що лише в чернетці, тут немає.</param>
/// <param name="UsedInDocumentCount">
/// У скількох документах (проєктів, документи яких читач бачить) обрано значенням шапки чи комірки або стоїть в історії
/// дозволів бодай один дозвіл типу (B56: документи, не сегменти); 0 — ніде (або читач не бачить жодного проєкту).
/// </param>
/// <param name="HeaderFields">Published header fields and how many permits have a value in each; a field only in the draft is not here.</param>
public sealed record PermitTypeUsageDto(
    int InstanceCount, IReadOnlyList<PermitTypeTableUsageDto> Tables, int UsedInDocumentCount,
    IReadOnlyList<PermitHeaderFieldUsageDto> HeaderFields);

/// <summary>A published header field and how many permits have a value in it.</summary>
/// <param name="Code">Code of the field.</param>
/// <param name="ValueCount">Permits with a value.</param>
public sealed record PermitHeaderFieldUsageDto(string Code, int ValueCount);
