// src/Ecr.Application/Calculations/MethodologyRenameHandler.cs
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Calculations;

/// <summary>Методологія після перейменування (ms-rename).</summary>
/// <param name="MethodologyId">Методологія.</param>
/// <param name="Code">Код — не змінюється.</param>
/// <param name="NameL10n">Назва — однакова для кожної мови; без назви — код.</param>
public sealed record MethodologyNameDto(int MethodologyId, string Code, LocalizedText NameL10n);

/// <summary>
/// Перейменовує методологію (ms-rename, рішення людини 08.12): одна назва на всі мови інтерфейсу, порожня — повернення
/// до коду, зміна — у журнал структурних змін.
/// </summary>
/// <remarks>
/// ⛔ Право — <c>Calculation.EditFormula</c>: людина сказала «те саме, що для правки методології», а методологію править
/// (заводить, править скрипт, вмикає трасування) саме воно. Назва чисел не змінює, тож не <c>Calculation.Publish</c>.
/// <para>
/// ⚠ Журнал — <c>aud.StructureChange</c> (<c>calc.Methodology</c>/<see cref="Operation"/>) у ТІЙ САМІЙ транзакції, що й
/// запис: хто, стара → нова назва. Повтор тієї самої назви — без запису.
/// </para>
/// </remarks>
public sealed class RenameMethodologyHandler(
    IMethodologyDraftStore drafts,
    IUnitOfWork uow,
    IAuditWriter audit,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock,
    IUiStringCatalog languages)
{
    /// <summary>Право на редагування методологій (`02-contracts.md` §9).</summary>
    public const string Permission = "Calculation.EditFormula";

    /// <summary>Тип запису журналу структурних змін.</summary>
    public const string EntityType = "calc.Methodology";

    /// <summary>Операція журналу структурних змін.</summary>
    public const string Operation = "Rename";

    /// <summary>Перейменовує методологію.</summary>
    /// <param name="methodologyId">Методологія.</param>
    /// <param name="name">Нова назва; порожня — назвою стає код.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Методологію з її поточною назвою.</returns>
    /// <exception cref="NotFoundException">Методології немає — <c>ECR-CALC-0404</c>.</exception>
    /// <exception cref="DomainException">Назва довша за 200 символів — <c>ECR-CALC-0422</c>.</exception>
    public async Task<MethodologyNameDto> HandleAsync(int methodologyId, string? name, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         ErrorCodes.Unauthorized, "Потрібна автентифікація.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });

        // ✎ ms-rename-lows (AC-1): мови — з реєстру sys_ecr.Language (D-95), а не зашитий перелік.
        var codes = (await languages.ListLanguagesAsync(ct).ConfigureAwait(false)).Select(l => l.Code).ToList();

        MethodologyNameDto? result = null;
        await uow.ExecuteInTransactionAsync(
            async innerCt =>
            {
                var methodology = await drafts.FindAsync(methodologyId, innerCt).ConfigureAwait(false)
                                  ?? throw MethodologyTraceSteps.NotFound(methodologyId);

                var before = methodology.NameL10n.Values.ToDictionary(pair => pair.Key, pair => pair.Value);
                if (methodology.Rename(name, codes))
                {
                    await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);

                    // ⚠ Нуль версії шаблону, як у прапора трейсу: назва — властивість контейнера методології.
                    await audit.WriteStructureChangeAsync(
                        new StructureChangeRecord(
                            ChangedAt: clock.UtcNow,
                            TemplateVersionId: 0,
                            EntityType: EntityType,
                            EntityId: methodology.Id,
                            ChangeClass: Domain.Enums.ChangeClass.Safe,
                            Operation: Operation,
                            OldJson: JsonSerializer.Serialize(new { nameL10n = before }),
                            NewJson: JsonSerializer.Serialize(new
                            {
                                methodologyId = methodology.Id,
                                code = methodology.Code,
                                nameL10n = methodology.NameL10n.Values,
                            }),
                            ChangeReason: null,
                            ChangedByUserId: userId,
                            CorrelationId: currentUser.CorrelationId),
                        innerCt).ConfigureAwait(false);
                }

                result = new MethodologyNameDto(methodology.Id, methodology.Code, methodology.NameL10n);
            },
            ct).ConfigureAwait(false);

        return result!;
    }
}
