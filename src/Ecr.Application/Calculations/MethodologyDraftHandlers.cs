// src/Ecr.Application/Calculations/MethodologyDraftHandlers.cs
using System.Globalization;
using Ecr.Application.Calculations.Dto;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Calculations;

/// <summary>
/// Усі версії методології, **включно з чернетками** (ФВ-9.15).
/// </summary>
/// <remarks>
/// ⛔ Окремий обробник, а не прапорець у <see cref="ListMethodologiesHandler"/>.
/// Той перелік описує, чим РАХУЮТЬ: він бере лише опубліковані версії й
/// обчислює межу вікна дії з початку наступної. Чернетка вікна не має, і
/// підмішати її туди означало б, що версія без дати потрапляє в перелік, за
/// яким вибирають методологію на період.
/// </remarks>
public sealed class ListMethodologyVersionsHandler(
    IMethodologyDraftStore drafts,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Право на читання версій (`02-contracts.md` §9).</summary>
    public const string Permission = "Calculation.View";

    /// <summary>Читає версії методології.</summary>
    /// <param name="methodologyId">Методологія.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Версії в порядку номера.</returns>
    /// <exception cref="NotFoundException">Методології немає.</exception>
    public async Task<IReadOnlyList<MethodologyDraftVersionDto>> HandleAsync(
        int methodologyId, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var methodology = await drafts.FindAsync(methodologyId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                "ECR-CALC-0404",
                $"Методології {methodologyId} не існує.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0404.methodology",
                    ["methodologyId"] = methodologyId.ToString(CultureInfo.InvariantCulture),
                });

        var versions = await drafts.GetAllVersionsAsync(methodologyId, ct).ConfigureAwait(false);

        return [.. versions.Select(Map)];
    }

    /// <summary>Складає DTO версії.</summary>
    /// <param name="version">Версія методології.</param>
    /// <returns>Версія для конфігуратора.</returns>
    /// <remarks>
    /// ⚠ <c>IsEditable</c> рахується з <c>Status</c> ТУТ, а не в клієнті.
    /// Клієнт, який виводить це сам, тримає другу копію правила «опублікована
    /// незмінна» (ФВ-13.2) — і саме вона розійдеться з доменом, коли з'явиться
    /// третій стан.
    /// </remarks>
    public static MethodologyDraftVersionDto Map(MethodologyVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);

        return new MethodologyDraftVersionDto(
            version.Id,
            version.Version,
            version.Status,
            version.Level,
            version.EffectiveFrom,
            version.NumericMode,
            version.CalendarMode,
            version.TraceLevel,
            version.Status == TemplateVersionStatus.Draft,
            version.CreatedByUserId,
            version.Engine);
    }
}

/// <summary>
/// Створює версію-чернетку — порожню або як **клон** наявної (ФВ-9.1).
/// </summary>
/// <remarks>
/// ⛔ Це єдиний спосіб змінити опубліковану версію. Вона незмінна за
/// побудовою (ФВ-13.2), бо на її числа вже посилаються подані форми; «зміна» —
/// це нова версія з власним вікном дії, і саме тому клонування є частиною
/// редагування, а не зручністю.
/// </remarks>
public sealed class CreateMethodologyVersionHandler(
    IMethodologyDraftStore drafts,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock,
    FormulaEngineAuthoring? formulaAuthoring = null)
{
    /// <summary>Право на редагування формул (`02-contracts.md` §9).</summary>
    /// <remarks>
    /// ⚠ Саме <c>EditFormula</c>, а не <c>Publish</c>. Чернетка нічого не
    /// рахує і нічого не змінює в поданих числах, доки її не опублікують;
    /// вимагати для неї небезпечне право означало б, що методолог не може
    /// почати роботу без старшого методолога.
    /// </remarks>
    public const string Permission = "Calculation.EditFormula";

    /// <summary>Межа колонки <c>Version</c> у <c>MethodologyVersionConfiguration</c>.</summary>
    public const int MaxVersionLength = 20;

    /// <summary>Створює чернетку.</summary>
    /// <param name="methodologyId">Методологія-контейнер.</param>
    /// <param name="versionNumber">Номер нової версії; унікальний у межах методології.</param>
    /// <param name="copyFromVersionId">
    /// Версія-джерело; <c>null</c> — порожня чернетка.
    /// </param>
    /// <param name="level">Рівень драбини виразності для порожньої чернетки.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Створену чернетку.</returns>
    /// <exception cref="NotFoundException">Методології або версії-джерела немає.</exception>
    /// <exception cref="BusinessRuleException">Номер версії вже зайнято.</exception>
    public Task<MethodologyDraftVersionDto> HandleAsync(
        int methodologyId,
        string versionNumber,
        int? copyFromVersionId,
        CalculationLevel level,
        CancellationToken ct)
        => HandleAsync(methodologyId, versionNumber, copyFromVersionId, level, engine: null, ct);

    /// <summary>Створює чернетку з вибором рушія порожньої версії (MS).</summary>
    /// <param name="methodologyId">Методологія-контейнер.</param>
    /// <param name="versionNumber">Номер нової версії; унікальний у межах методології.</param>
    /// <param name="copyFromVersionId">Версія-джерело; <c>null</c> — порожня чернетка.</param>
    /// <param name="level">Рівень драбини виразності для порожньої чернетки.</param>
    /// <param name="engine">
    /// Рушій порожньої чернетки; <c>null</c> — <c>Formulas</c> (як було до MS). Клон завжди лишає рушій і скрипт
    /// джерела; порожня версія-скрипт отримує заготовку <see cref="Scripting.ScriptStarter.Text"/>.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Створену чернетку.</returns>
    /// <exception cref="NotFoundException">Методології або версії-джерела немає.</exception>
    /// <exception cref="BusinessRuleException">Номер версії вже зайнято.</exception>
    public async Task<MethodologyDraftVersionDto> HandleAsync(
        int methodologyId,
        string versionNumber,
        int? copyFromVersionId,
        CalculationLevel level,
        MethodologyEngine? engine,
        CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        // ⛔ Номер приходить із тіла запиту: порожній давав `ArgumentException`, задовгий —
        // обрізання рядка в `calc.MethodologyVersion.Version`, і обидва ставали 500.
        if (string.IsNullOrWhiteSpace(versionNumber) || versionNumber.Length > MaxVersionLength)
        {
            throw new BusinessRuleException(
                ErrorCodes.MethodologyInvalid,
                $"Номер версії методології — від 1 до {MaxVersionLength} символів.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.versionNumber",
                    ["maxLength"] = MaxVersionLength.ToString(CultureInfo.InvariantCulture),
                });
        }

        var userId = currentUser.UserId
            ?? throw new AccessDeniedException(
                "ECR-AUTH-0401",
                "Анонімний запит не створює версій методології.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite" });

        var methodology = await drafts.FindAsync(methodologyId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                "ECR-CALC-0404",
                $"Методології {methodologyId} не існує.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0404.methodology",
                    ["methodologyId"] = methodologyId.ToString(CultureInfo.InvariantCulture),
                });

        var draft = await BuildAsync(methodology, versionNumber, copyFromVersionId, level, engine, userId, ct)
            .ConfigureAwait(false);

        // ⛔ Номер версії перевіряє АГРЕГАТ, а не запит. Два однакові номери
        // роблять посилання в аудиті неоднозначним заднім числом, і побачити
        // це можна лише поруч із сусідніми версіями (`UQ_MethodologyVersion`).
        methodology.AddVersion(draft);

        await drafts.SaveDraftAsync(draft, copyFromVersionId, ct).ConfigureAwait(false);

        return ListMethodologyVersionsHandler.Map(draft);
    }

    /// <summary>Готує чернетку: клон джерела або порожню версію.</summary>
    /// <param name="methodology">Методологія-контейнер.</param>
    /// <param name="versionNumber">Номер нової версії.</param>
    /// <param name="copyFromVersionId">Версія-джерело; <c>null</c> — порожня.</param>
    /// <param name="level">Рівень для порожньої чернетки.</param>
    /// <param name="engine">Рушій порожньої чернетки; <c>null</c> — формули.</param>
    /// <param name="userId">Автор.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Чернетку, ще не додану до агрегату.</returns>
    private async Task<MethodologyVersion> BuildAsync(
        Methodology methodology,
        string versionNumber,
        int? copyFromVersionId,
        CalculationLevel level,
        MethodologyEngine? engine,
        int userId,
        CancellationToken ct)
    {
        // ✎ P-1124-1 (24.11, «має бути тільки наш новий редакор»): з вимкненим формульним авторингом пропущений рушій
        // порожньої чернетки — скрипт, а явний Formulas — відмова.
        var formulasAllowed = FormulaEngineAuthoring.Allows(formulaAuthoring);

        if (copyFromVersionId is not { } sourceId)
        {
            if (!formulasAllowed)
            {
                engine ??= MethodologyEngine.Script;
                if (engine == MethodologyEngine.Formulas)
                {
                    throw FormulaEngineAuthoring.Retired("create", versionNumber);
                }
            }

            if (engine != MethodologyEngine.Script)
            {
                return new MethodologyVersion(methodology.Id, versionNumber, level, userId, clock.UtcNow);
            }

            // Порожня версія-скрипт: із заготовкою, щоб авторові було з чого почати (план 5.4).
            var empty = new MethodologyVersion(
                methodology.Id, versionNumber, level, userId, clock.UtcNow, MethodologyEngine.Script);
            empty.SetScript(Scripting.ScriptStarter.Text, Ecr.Scripting.ScriptCompiler.Hash(Scripting.ScriptStarter.Text));
            return empty;
        }

        var source = await drafts.FindVersionAsync(sourceId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                "ECR-CALC-0404",
                $"Версії методології {sourceId} не існує.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0404.version",
                    ["methodologyVersionId"] = sourceId.ToString(CultureInfo.InvariantCulture),
                });

        // ⚠ Джерело мусить належати ЦІЙ методології. Інакше клон успадкував би
        // формули чужого модуля, лишившись у переліку версій цього — і
        // розбіжність було б видно вже тільки в числах.
        if (source.MethodologyId != methodology.Id)
        {
            throw new BusinessRuleException(
                "ECR-CALC-0409",
                $"Версія {sourceId} належить методології {source.MethodologyId}, "
                + $"а не {methodology.Id}: клонувати її сюди не можна.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0409.versionWrongMethodology",
                    ["versionId"] = sourceId.ToString(CultureInfo.InvariantCulture),
                    ["sourceMethodologyId"] = source.MethodologyId.ToString(CultureInfo.InvariantCulture),
                    ["targetMethodologyId"] = methodology.Id.ToString(CultureInfo.InvariantCulture),
                });
        }

        // ⛔ Рівень береться з ДЖЕРЕЛА, а не з запиту. Клон, який змінив рівень
        // драбини (ФВ-9.2), — це вже інша методологія, а не її нова редакція.
        // ✎ P-1124-1: клон бере рушій джерела — клон формульної версії завів би нову формульну.
        if (!formulasAllowed && source.Engine != MethodologyEngine.Script)
        {
            throw FormulaEngineAuthoring.Retired("clone", source.Version);
        }

        return source.CloneAsDraft(versionNumber, userId, clock.UtcNow);
    }
}

/// <summary>Формули версії методології (ФВ-9.15).</summary>
public sealed class ListMethodologyFormulasHandler(
    IMethodologyStore methodologies,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Право на читання формул (`02-contracts.md` §9).</summary>
    public const string Permission = "Calculation.View";

    /// <summary>Читає формули версії.</summary>
    /// <param name="methodologyVersionId">Версія методології.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Формули в порядку обчислення.</returns>
    public async Task<IReadOnlyList<MethodologyFormulaDto>> HandleAsync(
        int methodologyVersionId, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var formulas = await methodologies
            .GetFormulasAsync(methodologyVersionId, ct)
            .ConfigureAwait(false);

        return [.. formulas.Select(MethodologyFormulaDto.Of)];
    }
}

