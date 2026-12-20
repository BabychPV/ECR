// src/Ecr.Application/Templates/Package/ExportTemplatePackageHandler.cs
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Templates.Package;

/// <summary>Файл пакета шаблону.</summary>
/// <param name="Content">JSON пакета (UTF-8).</param>
/// <param name="FileBaseName">Основа імені файлу: <c>&lt;код шаблону&gt;-&lt;версія&gt;</c>.</param>
/// <param name="Sha256">SHA-256 вмісту, шістнадцятковим рядком (той самий, що в журналі безпеки).</param>
public sealed record TemplatePackageFile(byte[] Content, string FileBaseName, string Sha256);

/// <summary>
/// <c>GET /api/v1/template-versions/{id}/export</c>: пакет <c>ecr-template-package</c> v1 — версія шаблону з
/// залежностями, без Id бази (DESIGN-TEMPLATE-PACKAGE-2026-12-02 §3). Право <c>Template.View</c>.
/// </summary>
/// <remarks>
/// <para>
/// ⚠ Право — те саме, що в читанні структури (<see cref="GetTemplateStructureHandler"/>): пакет показує рівно те, що
/// вже бачить конструктор, плюс довідники-залежності з усіма записами. Окремого права на експорт контракт не має.
/// </para>
/// <para>
/// ⛔ Подія журналу безпеки <see cref="ExportedEventType"/> — хто, код шаблону, версія, SHA-256 САМЕ тих байтів, які
/// пішли у відповідь: пакет серіалізується тут, а не форматером MVC, інакше хеш описував би інший текст.
/// </para>
/// </remarks>
public sealed class ExportTemplatePackageHandler(
    ITemplatePackageReader reader,
    IAuditWriter audit,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock)
{
    /// <summary>Право (`02-contracts.md` §9).</summary>
    public const string Permission = "Template.View";

    /// <summary>Тип події журналу безпеки.</summary>
    public const string ExportedEventType = "TemplatePackageExported";

    /// <summary>Розширення файлу пакета (без крапки).</summary>
    public const string FileExtension = "ecr-template.json";

    /// <summary>Тип вмісту відповіді.</summary>
    public const string ContentType = "application/json";

    /// <summary>
    /// Опції серіалізації пакета: camelCase, переліки іменами (як і весь API — <c>EcrJsonSerialization</c>), з відступами
    /// (файл читає й людина). Числа <c>decimal</c> пакет уже несе рядками.
    /// </summary>
    public static JsonSerializerOptions SerializerOptions { get; } = CreateOptions();

    /// <summary>Будує пакет, пише подію журналу безпеки й віддає файл.</summary>
    /// <param name="templateVersionId">Версія шаблону.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException"><c>ECR-TMPL-0404</c>: версії немає.</exception>
    public async Task<TemplatePackageFile> HandleAsync(int templateVersionId, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var source = await reader.ReadAsync(templateVersionId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                ErrorCodes.TemplateNotFound,
                $"Template version {templateVersionId} does not exist.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0404.templateVersion",
                    ["versionId"] = templateVersionId.ToString(CultureInfo.InvariantCulture),
                });

        await RequireRegistriesReadableAsync(source, ct).ConfigureAwait(false);

        // ⛔ D-588: пакет несе прив'язки розрахунку (вихід методології, предикат) — те, що окремий API читання прив'язок
        // віддає лише з `Calculation.View`. Версія з прив'язками без цього права — відмова всього експорту, а не пакет без
        // прив'язок: частковий пакет мовчки дав би версію без розрахунку.
        if (source.CalculationBindings is { Count: > 0 })
        {
            await PermissionCheck.RequireAsync(access, currentUser, BindingsReadPermission, ct).ConfigureAwait(false);
        }

        var now = clock.UtcNow;
        var package = TemplatePackageMapper.Map(source, now, ProductVersion);
        var content = JsonSerializer.SerializeToUtf8Bytes(package, SerializerOptions);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(content));

        await audit.WriteSecurityEventAsync(
            new SecurityEventRecord(
                now,
                ExportedEventType,
                TargetUserId: null,
                TargetRoleId: null,
                JsonSerializer.Serialize(new
                {
                    templateVersionId,
                    templateCode = package.Template.Code,
                    version = package.TemplateVersion.Version,
                    sha256,
                    bytes = content.Length,
                    registries = package.Dependencies.Registries.Count,
                    permitTypes = package.Dependencies.PermitTypes.Count,
                    warnings = package.Warnings.Count,
                }),
                currentUser.UserId ?? 0,
                currentUser.CorrelationId),
            ct).ConfigureAwait(false);

        return new TemplatePackageFile(
            content,
            ExportFileName.Sanitize($"{package.Template.Code}-{package.TemplateVersion.Version}", "template"),
            sha256);
    }

    /// <summary>
    /// ⛔ Пакет несе опис і ВСІ записи кожного довідника-залежності (зокрема реєстрів дозволів і досяжних через поля):
    /// читати їх тут можна лише тому, кому їх можна читати й напряму — та сама перевірка, що в
    /// <c>GetRegistryEntriesHandler</c> без документа (<c>Registry.View</c> або грант Read, заборона виграє). Хоч одна
    /// відмова — відмова всього експорту, без часткового пакета. Текст і деталі НЕ називають довідника: заборонений має
    /// лишатися невідрізненним від відсутнього (S18).
    /// </summary>
    private async Task RequireRegistriesReadableAsync(TemplatePackageSource source, CancellationToken ct)
    {
        foreach (var registry in source.Registries)
        {
            try
            {
                await Registries.RegistryAccess
                    .RequireAsync(access, currentUser, RegistryReadPermission, GrantLevel.Read, registry.Definition.Id, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is AccessDeniedException or NotFoundException)
            {
                throw new AccessDeniedException(
                    ErrorCodes.Forbidden,
                    "Шаблон посилається на довідники, які вам не можна читати: пакет не вивантажено.",
                    new Dictionary<string, object?> { ["messageKey"] = RegistriesDeniedMessageKey });
            }
        }
    }

    /// <summary>Право на читання довідників (як у <c>GetRegistryEntriesHandler</c>).</summary>
    public const string RegistryReadPermission = "Registry.View";

    /// <summary>Право на читання прив'язок розрахунку (як у читанні прив'язок методології).</summary>
    public const string BindingsReadPermission = "Calculation.View";

    /// <summary>Ключ відмови: шаблон посилається на довідник, якого не можна читати.</summary>
    public const string RegistriesDeniedMessageKey = "err.ECR-AUTH-0403.templateExportRegistries";

    private static string? ProductVersion { get; } = PublicApi.GetPublicBootstrapHandler.MarketingVersion(
        typeof(ExportTemplatePackageHandler).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
        };
        options.Converters.Add(new JsonStringEnumConverter());
        options.MakeReadOnly();
        return options;
    }
}
