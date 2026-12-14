using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Ecr.Scripting;

namespace Ecr.Application.Registries.Deletion;

/// <summary>Попередній перегляд архівування й видалення довідника.</summary>
/// <param name="RegistryDefId">Довідник.</param>
/// <param name="Code">Код (людина набирає його для остаточного видалення).</param>
/// <param name="NameL10n">Назва.</param>
/// <param name="IsArchived">Довідник у архіві.</param>
/// <param name="Counts">Власні рядки, що зникнуть при видаленні.</param>
/// <param name="Blockers">Посилання, що не дають архівувати чи видалити (порожньо — немає).</param>
/// <param name="ArchiveBlocker">Ключ причини, чому не можна архівувати; <c>null</c> — можна.</param>
/// <param name="RestoreBlocker">Ключ причини, чому не можна повернути з архіву; <c>null</c> — можна.</param>
/// <param name="PurgeBlocker">Ключ причини, чому не можна видалити остаточно; <c>null</c> — можна.</param>
/// <param name="Reported">Посилання неживих версій на виведений довідник (P4): показуються, не блокують.</param>
public sealed record RegistryDeletionPreviewDto(
    int RegistryDefId,
    string Code,
    LocalizedText NameL10n,
    bool IsArchived,
    RegistryDeletionCounts Counts,
    IReadOnlyList<RegistryDeletionBlocker> Blockers,
    string? ArchiveBlocker,
    string? RestoreBlocker,
    string? PurgeBlocker,
    IReadOnlyList<RegistryDeletionBlocker> Reported);

/// <summary>Тіло архівування чи повернення довідника.</summary>
/// <param name="Reason">Причина (обов'язкова; іде в журнал безпеки).</param>
public sealed record RegistryArchiveRequest(string? Reason);

/// <summary>Тіло остаточного видалення довідника.</summary>
/// <param name="Code">Код довідника, набраний людиною (точний збіг, з урахуванням регістру).</param>
/// <param name="Reason">Причина (обов'язкова; іде в журнал безпеки).</param>
public sealed record PurgeRegistryRequest(string? Code, string? Reason);

/// <summary>
/// ✎ 29.11 (P-1129-REGDEL, людина: «додай функцію видалення довідника але безпечну»): видалення довідника у ДВА кроки.
/// </summary>
/// <remarks>
/// <para>
/// Крок 1 — «Архівувати» (зворотний, «Повернути»): довідник зникає з переліків вибору й редакторів, нові прив'язки
/// (колонка, поле шапки) відмовляють (<c>LookupRegistryGuard</c> вимагає активний довідник), ручна правка записів —
/// 409 (<see cref="ExternalRegistryGuard.EnsureManualEditAllowed"/>); дані, історія й опис читаються як раніше.
/// Архівувати можна лише невикористаний довідник.
/// </para>
/// <para>
/// Крок 2 — «Видалити остаточно»: лише АРХІВОВАНИЙ і досі невикористаний; блокери перевіряються ЗНОВУ в тій самій
/// транзакції, що видаляє (замок застосунку + <c>UPDLOCK, HOLDLOCK</c> на рядок довідника + <c>HOLDLOCK</c> на таблиці
/// конфігурації); набраний код (точно) і причина. Системні довідники (склад газу, факели, HSE400, NAE, статуси, …) і
/// довідники з master-джерелом поза ECR — відмова завжди.
/// </para>
/// <para>
/// ⛔ Посилання методологій — за КОМПІЛЬОВАНИМИ кодами скрипта (<c>CompiledScript.RegistryCodes</c>), а не підрядком:
/// <c>LIKE '%cl1%'</c> хибно знаходив <c>HCL15</c>. Решта виразів (формули, правила, фільтри, JSON налаштувань) —
/// збіг коду як цілого слова, плюс <c>registryDefId: N</c> у JSON. Скрипт, що не розбирається синтаксично, — теж
/// цілим словом (обережно: краще зайва відмова, ніж зламана методологія).
/// </para>
/// <para>
/// ⛔ Право — НОВЕ <see cref="Permission"/> (<c>Registry.Delete</c>), глобальне, не небезпечне за прапорцем: з вбудованих
/// ролей його бере лише <c>SystemAdministrator</c> шаблоном <c>%</c> — прецедент <c>Project.DeleteWithData</c>. Чому не
/// <c>Registry.EditDefinition</c>: його має <c>TemplateAdministrator</c>, а незворотне стирання довідника — дія
/// адміністратора системи (рішення людини).
/// </para>
/// </remarks>
public sealed class RegistryDeletionHandler(
    IRegistryDeletionStore store,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock)
{
    /// <summary>Право.</summary>
    public const string Permission = "Registry.Delete";

    /// <summary>Подія журналу безпеки: архівовано.</summary>
    public const string ArchivedEventType = "RegistryArchived";

    /// <summary>Подія журналу безпеки: повернуто з архіву.</summary>
    public const string RestoredEventType = "RegistryRestored";

    /// <summary>Подія журналу безпеки: видалено остаточно.</summary>
    public const string DeletedEventType = "RegistryDeleted";

    /// <summary>Найдовша причина.</summary>
    public const int MaxReasonLength = 500;

    /// <summary>Ключ відмови «довідник використовується».</summary>
    public const string InUseKey = "err.ECR-REG-0409.registryInUse";

    /// <summary>Ключ відмови «системний довідник».</summary>
    public const string SystemKey = "err.ECR-REG-0409.registrySystem";

    /// <summary>Ключ відмови «вже в архіві».</summary>
    public const string AlreadyArchivedKey = "err.ECR-REG-0409.registryAlreadyArchived";

    /// <summary>Ключ відмови «спершу архівуйте» (видалення чи повернення не архівованого).</summary>
    public const string NotArchivedKey = "err.ECR-REG-0409.registryNotArchived";

    /// <summary>Ключ відмови «набраний код не збігся».</summary>
    public const string CodeMismatchKey = "err.ECR-REG-0422.purgeCodeMismatch";

    /// <summary>Ключ відмови «причина обов'язкова».</summary>
    public const string ReasonRequiredKey = "err.ECR-REG-0422.deletionReasonRequired";

    /// <summary>Вид блокера «системний довідник».</summary>
    public const string SystemKind = "system";

    /// <summary>Вид блокера «довідник дозволів» (група, тип, таблиця типу).</summary>
    public const string PermitKind = "permit";

    /// <summary>Вид блокера «скрипт методології».</summary>
    public const string ScriptKind = "methodologyScript";

    /// <summary>Вид блокера «вираз чи налаштування».</summary>
    public const string ExpressionKind = "expression";

    /// <summary>
    /// ✎ no-hardcode-templates PR6 (людина 14.12): захищений — за ДАНИМИ довідника (<c>DeletionPolicy = Protected</c> або
    /// системна роль <c>SystemRole</c>), а не за переліком кодів у коді. Довідники факелів, які провізор створює на свіжій
    /// базі без ролі, лишаються захищеними за переліком провізора, доки провізор не ставить роль сам (PR8 картки).
    /// </summary>
    /// <param name="facts">Факти довідника.</param>
    /// <returns><c>true</c> — видалення й архівування заборонені.</returns>
    public static bool IsProtected(RegistryDeletionFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        return facts.DeletionPolicy == RegistryDeletionPolicy.Protected
            || facts.SystemRole is not null
            || FlaringRegistryLock.RegistryCodes.Contains(facts.Code, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// ✎ no-hardcode-templates PR6: сховище видалення визначає «виведений» за <c>DeletionPolicy = Retired</c>; перелік лишився лише
    /// для перевірки публікації (згадка ВЖЕ видаленого довідника — рядка з політикою немає) і зникне разом із кодом
    /// <c>LAND_HSE400_*</c> (PR5 картки).
    /// ✎ P4 (P-1130-ALL-IN-NEXT): довідники, які код застосунку більше НЕ читає, — видаляються штатною двокроковою функцією, коли
    /// на них не посилається жодна ЖИВА версія (те саме визначення, що в міграції P4: <c>SourceBindingDropSql</c>). Посилання
    /// чернеток, замінених і виведених версій показуються (<see cref="Reported"/>), але не блокують. Решта довідників — як доти.
    /// </summary>
    public static readonly IReadOnlySet<string> RetiredCodes = new HashSet<string>(
        [Hse400CompositionMapping.RegistryCode], StringComparer.OrdinalIgnoreCase);

    /// <summary>Попередній перегляд: що зникне і що заважає.</summary>
    /// <param name="code">Код довідника.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="AccessDeniedException">Немає права.</exception>
    /// <exception cref="NotFoundException">Довідника немає або він під забороною.</exception>
    public async Task<RegistryDeletionPreviewDto> PreviewAsync(string code, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);

        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        var facts = await store.ReadFactsAsync(code, lockForChange: false, ct).ConfigureAwait(false)
                    ?? throw RegistryAccess.NotFound(code);
        RegistryAccess.EnsureNotDenied(profile, facts.RegistryDefId, code);

        var blockers = Blockers(facts);
        return new RegistryDeletionPreviewDto(
            facts.RegistryDefId,
            facts.Code,
            facts.NameL10n,
            facts.IsArchived,
            facts.Counts,
            blockers,
            ArchiveBlockerKey(facts, blockers),
            RestoreBlockerKey(facts, blockers),
            PurgeBlockerKey(facts, blockers),
            Reported(facts));
    }

    /// <summary>Архівовані довідники.</summary>
    /// <param name="ct">Скасування.</param>
    public async Task<IReadOnlyList<ArchivedRegistryDto>> ListArchivedAsync(CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        var archived = await store.ListArchivedAsync(ct).ConfigureAwait(false);
        return [.. archived.Where(r => !RegistryAccess.IsDenied(profile, r.Id))];
    }

    /// <summary>Крок 1: архівує невикористаний довідник.</summary>
    /// <param name="code">Код довідника.</param>
    /// <param name="request">Причина.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="BusinessRuleException">409: уже в архіві, системний або використовується.</exception>
    public Task ArchiveAsync(string code, RegistryArchiveRequest request, CancellationToken ct)
        => ChangeAsync(code, request?.Reason, archive: true, ct);

    /// <summary>Повертає довідник з архіву.</summary>
    /// <param name="code">Код довідника.</param>
    /// <param name="request">Причина.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="BusinessRuleException">409: не в архіві або системний.</exception>
    public Task RestoreAsync(string code, RegistryArchiveRequest request, CancellationToken ct)
        => ChangeAsync(code, request?.Reason, archive: false, ct);

    /// <summary>Крок 2: видаляє архівований невикористаний довідник остаточно.</summary>
    /// <param name="code">Код довідника (зі шляху).</param>
    /// <param name="request">Набраний код і причина.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="DomainException">422: код не збігся або причини немає.</exception>
    /// <exception cref="BusinessRuleException">409: не в архіві, системний або використовується.</exception>
    public async Task PurgeAsync(string code, PurgeRegistryRequest request, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentNullException.ThrowIfNull(request);

        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        var userId = RequireUser();
        var reason = RequireReason(request.Reason);

        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // ⛔ Факти — ЗНОВУ, у транзакції й під замком: перевірка, зроблена при архівуванні чи в перегляді, нічого не
            // доводить про «зараз» (за цей час могла з'явитися колонка шаблону, ребро методології, дані документа).
            var facts = await store.ReadFactsAsync(code, lockForChange: true, innerCt).ConfigureAwait(false)
                        ?? throw RegistryAccess.NotFound(code);
            RegistryAccess.EnsureNotDenied(profile, facts.RegistryDefId, code);

            // ⛔ Код — точний збіг (з урахуванням регістру): саме він стоїть у заголовку діалогу.
            if (!string.Equals(request.Code?.Trim(), facts.Code, StringComparison.Ordinal))
            {
                throw new DomainException(
                    "ECR-REG-0422",
                    $"Набраний код не збігається з кодом довідника {facts.Code}.",
                    new Dictionary<string, object?> { ["messageKey"] = CodeMismatchKey, ["registryCode"] = facts.Code });
            }

            var blockers = Blockers(facts);
            Refuse(facts, blockers, PurgeBlockerKey(facts, blockers));

            var deleted = await store.PurgeAsync(facts.RegistryDefId, innerCt).ConfigureAwait(false);

            // ⛔ Журнал — у тій самій транзакції: збій між видаленням і записом не лишає стирання без сліду.
            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    clock.UtcNow,
                    DeletedEventType,
                    TargetUserId: null,
                    TargetRoleId: null,
                    JsonSerializer.Serialize(new
                    {
                        registryDefId = facts.RegistryDefId,
                        code = facts.Code,
                        reason,
                        counts = deleted,
                        reported = Reported(facts).Select(r => r.Location).ToList(),
                    }),
                    userId,
                    currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);
            await WriteStructureChangeAsync(facts, "Purge", reason, userId, innerCt).ConfigureAwait(false);
            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Блокери: посилання з бази, тексти, що називають довідник, і системність.</summary>
    /// <param name="facts">Факти.</param>
    public static IReadOnlyList<RegistryDeletionBlocker> Blockers(RegistryDeletionFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        var result = new List<RegistryDeletionBlocker>();
        if (IsProtected(facts))
        {
            result.Add(new RegistryDeletionBlocker(SystemKind, "code:" + facts.Code, 1));
        }

        // FLERT/AF: master поза ECR — синк повернув би довідник або впав би на відсутньому (ExternalRegistryGuard).
        if (facts.SourceKind != RegistrySourceKind.Local)
        {
            result.Add(new RegistryDeletionBlocker(SystemKind, "sourceKind:" + facts.SourceKind, 1));
        }

        result.AddRange(facts.References);

        var word = WordPattern(facts.Code);
        var json = JsonIdPattern(facts.RegistryDefId);
        foreach (var text in facts.Texts.Where(t => t.Blocks))
        {
            if (Names(text, facts.Code, word, json) is { } kind)
            {
                result.Add(new RegistryDeletionBlocker(kind, text.Location, 1));
            }
        }

        return result;
    }

    /// <summary>✎ P4: посилання неживих версій на виведений довідник — показуються, не блокують.</summary>
    /// <param name="facts">Факти.</param>
    public static IReadOnlyList<RegistryDeletionBlocker> Reported(RegistryDeletionFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        var word = WordPattern(facts.Code);
        var json = JsonIdPattern(facts.RegistryDefId);
        return
        [
            .. facts.ReportedReferences ?? [],
            .. facts.Texts.Where(t => !t.Blocks)
                .Select(t => (Kind: Names(t, facts.Code, word, json), t.Location))
                .Where(t => t.Kind is not null)
                .Select(t => new RegistryDeletionBlocker(t.Kind!, t.Location, 1)),
        ];
    }

    /// <summary>Ключ причини, чому не можна архівувати; <c>null</c> — можна.</summary>
    /// <param name="facts">Факти.</param>
    /// <param name="blockers">Блокери.</param>
    public static string? ArchiveBlockerKey(RegistryDeletionFacts facts, IReadOnlyList<RegistryDeletionBlocker> blockers)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(blockers);

        if (facts.IsArchived)
        {
            return AlreadyArchivedKey;
        }

        return InUseOrSystem(blockers);
    }

    /// <summary>Ключ причини, чому не можна повернути з архіву; <c>null</c> — можна.</summary>
    /// <param name="facts">Факти.</param>
    /// <param name="blockers">Блокери.</param>
    /// <remarks>
    /// ⚠ Повернення не перевіряє «використовується»: активний довідник нікому не шкодить. Але неактивний довідник
    /// групи дозволів (деактивована група) чи системний — не «архів», і повертати його тут не можна.
    /// </remarks>
    public static string? RestoreBlockerKey(RegistryDeletionFacts facts, IReadOnlyList<RegistryDeletionBlocker> blockers)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(blockers);

        if (!facts.IsArchived)
        {
            return NotArchivedKey;
        }

        return blockers.Any(b => b.Kind is SystemKind or PermitKind) ? SystemKey : null;
    }

    /// <summary>Ключ причини, чому не можна видалити остаточно; <c>null</c> — можна.</summary>
    /// <param name="facts">Факти.</param>
    /// <param name="blockers">Блокери.</param>
    public static string? PurgeBlockerKey(RegistryDeletionFacts facts, IReadOnlyList<RegistryDeletionBlocker> blockers)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(blockers);

        if (blockers.Any(b => b.Kind == SystemKind))
        {
            return SystemKey;
        }

        // ⛔ Крок 2 — лише після кроку 1: архів тримає довідник поза обігом, і людина бачить наслідки до незворотного.
        if (!facts.IsArchived)
        {
            return NotArchivedKey;
        }

        return blockers.Count > 0 ? InUseKey : null;
    }

    private static string? InUseOrSystem(IReadOnlyList<RegistryDeletionBlocker> blockers)
    {
        if (blockers.Any(b => b.Kind == SystemKind))
        {
            return SystemKey;
        }

        return blockers.Count > 0 ? InUseKey : null;
    }

    /// <summary>Чи текст називає довідник; вид блокера або <c>null</c>.</summary>
    private static string? Names(RegistryTextSource text, string code, Regex word, Regex json)
    {
        if (text.IsScript)
        {
            var compilation = ScriptCompiler.Compile(
                text.Text, new ScriptCompileOptions(text.NumericMode, text.IsLibrary, IsModuleLevel: text.IsModuleLevel));

            // ⚠ Семантичні помилки (невідомий імпорт тощо) скрипт не скасовують: коди довідників є й тоді.
            if (compilation.Script is { } script)
            {
                return script.RegistryCodes.Any(c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase))
                    ? ScriptKind
                    : null;
            }

            // Синтаксично зламаний (чернетка) — обережно, цілим словом.
            return word.IsMatch(text.Text) ? ScriptKind : null;
        }

        return word.IsMatch(text.Text) || json.IsMatch(text.Text) ? ExpressionKind : null;
    }

    /// <summary>Код довідника як ціле слово: <c>cl1</c> не збігається з <c>HCL15</c>.</summary>
    internal static Regex WordPattern(string code)
        => new(
            @"(?<![\p{L}\p{N}_])" + Regex.Escape(code) + @"(?![\p{L}\p{N}_])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(2));

    /// <summary>Ідентифікатор довідника в JSON налаштувань (<c>"refRegistryDefId": 54</c>).</summary>
    internal static Regex JsonIdPattern(int registryDefId)
        => new(
            "RegistryDefId\"?\\s*[:=]\\s*\"?" + registryDefId.ToString(CultureInfo.InvariantCulture) + "(?![0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(2));

    private async Task ChangeAsync(string code, string? rawReason, bool archive, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);

        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        var userId = RequireUser();
        var reason = RequireReason(rawReason);

        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            var facts = await store.ReadFactsAsync(code, lockForChange: true, innerCt).ConfigureAwait(false)
                        ?? throw RegistryAccess.NotFound(code);
            RegistryAccess.EnsureNotDenied(profile, facts.RegistryDefId, code);

            var blockers = Blockers(facts);
            Refuse(facts, blockers, archive ? ArchiveBlockerKey(facts, blockers) : RestoreBlockerKey(facts, blockers));

            await store.SetArchivedAsync(facts.RegistryDefId, archive, innerCt).ConfigureAwait(false);
            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    clock.UtcNow,
                    archive ? ArchivedEventType : RestoredEventType,
                    TargetUserId: null,
                    TargetRoleId: null,
                    JsonSerializer.Serialize(new { registryDefId = facts.RegistryDefId, code = facts.Code, reason, counts = facts.Counts }),
                    userId,
                    currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);
            await WriteStructureChangeAsync(facts, archive ? "Archive" : "Restore", reason, userId, innerCt).ConfigureAwait(false);
            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private Task WriteStructureChangeAsync(RegistryDeletionFacts facts, string operation, string reason, int userId, CancellationToken ct)
        => audit.WriteStructureChangeAsync(
            new StructureChangeRecord(
                clock.UtcNow,
                TemplateVersionId: 0,
                EntityType: "cfg.RegistryDef",
                EntityId: facts.RegistryDefId,
                ChangeClass: ChangeClass.Guarded,
                Operation: operation,
                OldJson: JsonSerializer.Serialize(new { code = facts.Code, isArchived = facts.IsArchived }),
                NewJson: operation == "Purge" ? null : JsonSerializer.Serialize(new { code = facts.Code, isArchived = operation == "Archive" }),
                ChangeReason: reason,
                ChangedByUserId: userId,
                CorrelationId: currentUser.CorrelationId),
            ct);

    private int RequireUser()
        => currentUser.UserId
           ?? throw new AccessDeniedException(
               "ECR-AUTH-0401", "Анонімний запит не може змінювати довідник.",
               new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite" });

    private static string RequireReason(string? raw)
    {
        var reason = raw?.Trim() ?? string.Empty;
        if (reason.Length is > 0 and <= MaxReasonLength)
        {
            return reason;
        }

        throw new DomainException(
            "ECR-REG-0422",
            reason.Length == 0 ? "Причина обов'язкова." : $"Причина довша за {MaxReasonLength} символів.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = ReasonRequiredKey,
                ["maxLength"] = MaxReasonLength.ToString(CultureInfo.InvariantCulture),
            });
    }

    /// <summary>Відмова 409, якщо є ключ причини; подробиці називають види й місця посилань.</summary>
    private static void Refuse(RegistryDeletionFacts facts, IReadOnlyList<RegistryDeletionBlocker> blockers, string? key)
    {
        if (key is null)
        {
            return;
        }

        var message = key switch
        {
            AlreadyArchivedKey => $"Довідник {facts.Code} уже в архіві.",
            NotArchivedKey => $"Довідник {facts.Code} не в архіві: спершу архівуйте його.",
            SystemKey => $"Довідник {facts.Code} системний або синхронізується ззовні — архівувати чи видалити його не можна.",
            _ => $"Довідник {facts.Code} використовується ({blockers.Count}): спершу приберіть посилання.",
        };

        throw new BusinessRuleException(
            ErrorCodes.RegistryEntryInUse,
            message,
            new Dictionary<string, object?>
            {
                ["messageKey"] = key,
                ["registryCode"] = facts.Code,
                ["count"] = blockers.Count.ToString(CultureInfo.InvariantCulture),
                ["kinds"] = string.Join(", ", blockers.Select(b => b.Kind).Distinct(StringComparer.Ordinal)),
                ["locations"] = string.Join(", ", blockers.Take(10).Select(b => b.Location)),
            });
    }
}
