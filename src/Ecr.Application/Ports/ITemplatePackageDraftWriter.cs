// src/Ecr.Application/Ports/ITemplatePackageDraftWriter.cs
using Ecr.Application.Templates.Package;
using Ecr.Application.Templates.Package.Import;

namespace Ecr.Application.Ports;

/// <summary>
/// Записує ЧЕРНЕТКУ версії шаблону з пакета (імпорт, DESIGN-TEMPLATE-PACKAGE-2026-12-02 §4): новий шаблон або нова версія
/// наявного. Кличеться ЛИШЕ всередині транзакції викликача (<c>IUnitOfWork.ExecuteInTransactionAsync</c>) і сам не комітить.
/// </summary>
public interface ITemplatePackageDraftWriter
{
    /// <summary>Записує чернетку; посилання на довідники, записи й одиниці — за кодами з бази.</summary>
    /// <param name="package">Пакет (план уже чистий).</param>
    /// <param name="versionNumber">Номер чернетки з плану.</param>
    /// <param name="userId">Автор.</param>
    /// <param name="utcNow">Момент створення.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<TemplateImportWriteResult> WriteAsync(
        TemplatePackageDto package, string versionNumber, int userId, DateTime utcNow, CancellationToken ct);
}
