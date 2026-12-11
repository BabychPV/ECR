// src/Ecr.Domain/Entities/External/SourceEntityColumn.cs
using Ecr.Domain.Enums;

namespace Ecr.Domain.Entities.External;

/// <summary>
/// Обрана колонка сутності збору з роллю (<c>ext.SourceEntityColumn</c>, integ-pi-source-wizard lane 2). Не обрані колонки не
/// зберігаються — «не читається». Набір задає лише <see cref="SourceEntity.ConfigureColumns"/>.
/// </summary>
public sealed class SourceEntityColumn
{
    private SourceEntityColumn() { }

    internal SourceEntityColumn(string columnName, SourceColumnRole role, string ecrName, string? dataType, int ordinal)
    {
        ColumnName = columnName;
        Role = role;
        EcrName = ecrName;
        DataType = dataType;
        Ordinal = ordinal;
    }

    /// <summary>Ім'я колонки в джерелі.</summary>
    public string ColumnName { get; private set; } = null!;

    /// <summary>Роль колонки.</summary>
    public SourceColumnRole Role { get; private set; }

    /// <summary>Назва в ECR (унікальна в сутності).</summary>
    public string EcrName { get; private set; } = null!;

    /// <summary>Тип із метаданих джерела; <c>null</c> — невідомий.</summary>
    public string? DataType { get; private set; }

    /// <summary>Порядок у наборі (з 1).</summary>
    public int Ordinal { get; private set; }
}
