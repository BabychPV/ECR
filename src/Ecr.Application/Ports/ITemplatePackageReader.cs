// src/Ecr.Application/Ports/ITemplatePackageReader.cs
using Ecr.Application.Templates.Package;

namespace Ecr.Application.Ports;

/// <summary>
/// Читає повний граф версії шаблону з залежностями для пакета <c>ecr-template-package</c> (експорт шаблону,
/// DESIGN-TEMPLATE-PACKAGE-2026-12-02 §3). Лише читання, без відстеження змін.
/// </summary>
public interface ITemplatePackageReader
{
    /// <summary>Граф версії; <c>null</c> — версії немає.</summary>
    /// <param name="templateVersionId">Версія шаблону.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="includeDependencies">
    /// <c>false</c> — лише структура версії, без довідників і типів дозволів (порівняння версій за кодами в імпорті).
    /// </param>
    public Task<TemplatePackageSource?> ReadAsync(int templateVersionId, CancellationToken ct, bool includeDependencies = true);
}
