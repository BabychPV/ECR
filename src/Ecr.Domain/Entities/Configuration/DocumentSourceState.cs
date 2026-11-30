// src/Ecr.Domain/Entities/Configuration/DocumentSourceState.cs
namespace Ecr.Domain.Entities.Configuration;

/// <summary>
/// B80: з якого стану документа-джерела споживачі беруть дані (<see cref="Template.SourceState"/>).
/// </summary>
public enum DocumentSourceState : byte
{
    /// <summary>Будь-який стан, як до B80 (умовчання сіду; рішення людини: кожен стенд стартує тут).</summary>
    Any = 0,

    /// <summary>Лише затверджений місяць джерела («так лише з погодженого HSE400», 16.11); інший місяць — без даних.</summary>
    ApprovedOnly = 1,
}

/// <summary>B80: як поводитися з правкою джерела, що зачіпає залежні документи (споживає N5).</summary>
public enum DocumentSourcePolicy : byte
{
    /// <summary>Без запиту.</summary>
    None = 0,

    /// <summary>Запит без причини.</summary>
    Warn = 1,

    /// <summary>Запит із причиною (умовчання сіду, дизайн 13.11).</summary>
    ConfirmWithReason = 2,

    /// <summary>Відмова, доки є затверджений залежний місяць.</summary>
    Block = 3,
}
