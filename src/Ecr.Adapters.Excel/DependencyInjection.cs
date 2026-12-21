using Ecr.Application.Ports;
using Microsoft.Extensions.DependencyInjection;

namespace Ecr.Adapters.Excel;

/// <summary>Registration of the Excel adapters.</summary>
public static class DependencyInjection
{
    /// <summary>Adds export, import and their helper classes.</summary>
    /// <remarks>
    /// ⚠ Import is registered ONLY together with <see cref="ImportDiffBuilder"/>:
    /// import without a diff preview is forbidden (FR-4.3), and
    /// a missing diff builder would make this ban unenforceable -
    /// the container simply would not create the importer, and the error would be seen on
    /// a live request.
    ///
    /// ⚠ Scoped, not Singleton: both work with <c>DbContext</c> through
    /// ports, and that one is scoped. A Singleton would hold one context for all
    /// concurrent exports.
    /// </remarks>
    public static IServiceCollection AddExcelAdapters(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // Stateless - hence Singleton: style and formula translation are pure
        // functions of their arguments.
        services.AddSingleton<StyleMapper>();
        services.AddSingleton<FormulaTranslator>();

        services.AddScoped<ImportDiffBuilder>();
        services.AddScoped<IExcelExporter, ExcelExporter>();
        services.AddScoped<IExcelImporter, ExcelImporter>();

        // Generic registry import engine (NAE plan N4); its target and resolvers come from the host (permit lane N3).
        services.AddScoped<Ecr.Application.RegistryImport.RegistryImportService>();
        services.AddScoped<Ecr.Application.RegistryImport.IRegistryFileImporter, RegistryImport.ExcelRegistryImporter>();

        // NAE tree import without AF (template, safety gate, first visible sheet as text). Stateless.
        services.AddSingleton<Ecr.Application.Registries.Nae.INaeTreeWorkbook, RegistryImport.NaeTreeWorkbook>();

        // «Import file…» of a permit table: one .xlsx sheet as text, same safety gate. Stateless.
        services.AddSingleton<IPermitImportWorkbook, RegistryImport.PermitImportWorkbook>();

        // Reference-book export workbook (RT-16): likewise stateless and without ports.
        services.AddSingleton<IRegistryWorkbookWriter, RegistryWorkbookWriter>();

        return services;
    }
}
