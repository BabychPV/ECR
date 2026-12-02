// src/Ecr.Application/Ports/ITemplateImportStateReader.cs
using Ecr.Application.Templates.Package;
using Ecr.Application.Templates.Package.Import;

namespace Ecr.Application.Ports;

/// <summary>
/// Стан бази, проти якого планується імпорт пакета шаблону (DESIGN-TEMPLATE-PACKAGE-2026-12-02 §4): наявний шаблон із тим
/// самим кодом і його версії, наявні довідники, типи й групи дозволів із кодами з пакета (у формі пакета), одиниці,
/// методології й зайняті коди зв'язків. Лише читання.
/// </summary>
public interface ITemplateImportStateReader
{
    /// <summary>Читає стан для пакета.</summary>
    /// <param name="package">Пакет, який планується імпортувати.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<TemplateImportState> ReadAsync(TemplatePackageDto package, CancellationToken ct);
}
