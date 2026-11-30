// src/Ecr.Application/Ports/IDocumentSourceStore.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>✎ P4: шаблони-джерела прямого посилання (<c>DOCVALUE</c>) і їхні налаштування (<c>cfg.Template</c>).</summary>
public interface IDocumentSourceStore
{
    /// <summary>Усі джерела із споживачами з графа залежностей.</summary>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<DocumentSourceView>> ListAsync(CancellationToken ct);

    /// <summary>Шаблон-джерело під блокуванням рядка (у транзакції); <c>null</c> — не джерело чи немає.</summary>
    /// <param name="templateId">Шаблон.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<Template?> LockAsync(int templateId, CancellationToken ct);

    /// <summary>Обрані документи-джерела року — по одному на проєкт.</summary>
    /// <param name="templateId">Шаблон.</param>
    /// <param name="year">Рік.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<SourceDocumentFacts>> ChosenSourceDocumentsAsync(int templateId, int year, CancellationToken ct);

    /// <summary>Роки, за які є документи-джерела.</summary>
    /// <param name="templateId">Шаблон.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<int>> SourceYearsAsync(int templateId, CancellationToken ct);

    /// <summary>Зберігає зміни.</summary>
    /// <param name="ct">Токен скасування.</param>
    public Task SaveAsync(CancellationToken ct);
}

/// <summary>Джерело для переліку.</summary>
/// <param name="TemplateId">Шаблон-джерело.</param>
/// <param name="TemplateCode">Код шаблону.</param>
/// <param name="SourceState">Стан-ворота.</param>
/// <param name="Policy">Політика згоди.</param>
/// <param name="RecalculateDependents">Ставити перерахунок залежних.</param>
/// <param name="ConsumerTemplateCodes">Шаблони-споживачі (з графа).</param>
/// <param name="StateChangedAt">Остання зміна стану, UTC.</param>
public sealed record DocumentSourceView(
    int TemplateId,
    string TemplateCode,
    DocumentSourceState SourceState,
    DocumentSourcePolicy Policy,
    bool RecalculateDependents,
    IReadOnlyList<string> ConsumerTemplateCodes,
    DateTime? StateChangedAt);

/// <summary>Факти обраного документа-джерела.</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="PeriodKind">Періодичність проєкту.</param>
/// <param name="WorkflowMode">Режим погодження версії.</param>
public sealed record SourceDocumentFacts(long DocumentId, PeriodKind PeriodKind, WorkflowMode WorkflowMode);
