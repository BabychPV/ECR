// src/Ecr.Domain/Entities/External/SourceElementKey.cs
using Ecr.Domain.Abstractions;

namespace Ecr.Domain.Entities.External;

/// <summary>
/// ✎ огляд L #1312 MED-2: власник адреси збору (<c>ext.SourceElementKey</c>) — котрому елементу AF (за ID) належить адреса
/// <c>елемент|атрибут</c> сутності.
/// </summary>
/// <remarks>
/// Адреса — частина природного ключа сирої точки (<see cref="RawDataPoint"/>: сутність × адреса × час). Імена елементів AF
/// не унікальні: коли однойменний елемент зʼявляється ПІСЛЯ збору, наявний елемент мусить лишити свою адресу, інакше його
/// історія розколюється на дві. Тому адресу, раз видану елементу, запамʼятовано тут і більше не переприсвоюють: елемент
/// із записом лишає свою адресу (навіть після перейменування чи зникнення двійника), а новий однойменний отримує
/// <c>ім'я{ID}|атрибут</c>. Даних не мігруємо: наявні адреси лишаються як є, власника першого збору записує перший прогін.
/// </remarks>
public sealed class SourceElementKey : Entity<long>
{
    /// <summary>Стеля довжини адреси — та сама, що в <c>ext.RawDataPoint.SourcePath</c>.</summary>
    public const int MaxSourcePathLength = 400;

    private SourceElementKey() { }

    /// <summary>Записує власника адреси.</summary>
    /// <param name="sourceEntityId">Сутність джерела.</param>
    /// <param name="sourcePath">Адреса збору.</param>
    /// <param name="elementId">ID елемента AF.</param>
    public SourceElementKey(int sourceEntityId, string sourcePath, string elementId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(elementId);

        SourceEntityId = sourceEntityId;
        SourcePath = sourcePath;
        ElementId = elementId;
    }

    /// <summary>Сутність джерела.</summary>
    public int SourceEntityId { get; private set; }

    /// <summary>Адреса збору (<c>елемент|атрибут</c> або <c>ім'я{ID}|атрибут</c>).</summary>
    public string SourcePath { get; private set; } = null!;

    /// <summary>ID елемента AF, якому належить адреса.</summary>
    public string ElementId { get; private set; } = null!;
}
