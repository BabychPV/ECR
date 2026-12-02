namespace Ecr.Application.Ports;

/// <summary>Роки, у яких проєкти мають періоди (✎ b27 documents-years): варіанти фільтра «Year» переліку документів.</summary>
/// <remarks>
/// ⚠ Лише запит за ПЕРЕДАНИМИ проєктами: межу видимості (<c>ListDocumentsHandler.ReadableProjects</c>) ставить викликач, порт
/// сам нічого не вгадує і без переліку проєктів віддає порожньо.
/// </remarks>
public interface IProjectYearsReader
{
    /// <summary>Різні роки (<c>PeriodKey / 100</c>) періодів проєктів, від новішого.</summary>
    /// <param name="projectIds">Проєкти, які читач бачить; порожньо — порожній результат без звернення до бази.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<int>> ListYearsAsync(IReadOnlyCollection<int> projectIds, CancellationToken ct);
}
