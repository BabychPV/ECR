// src/Ecr.Infrastructure/Jobs/FlertRegistryProvisioner.cs
using Ecr.Application.Errors;
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Flert;
using Ecr.Application.Registries.Rules;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Коди довідників дзеркала FLERT (тести підставляють свої, щоб не ділити спільну базу).</summary>
/// <param name="Stream">Потоки.</param>
/// <param name="Case">Кейси.</param>
/// <param name="Composition">Рядки складу.</param>
/// <param name="Component">Компоненти.</param>
/// <remarks>
/// ✎ no-hardcode-templates PR7: робочі довідники (<see cref="ByRole"/>) знаходяться за системною роллю; код — лише ім'я
/// при створенні (<see cref="SystemRegistryCodes"/>). Тестові (з міткою) — за кодом і без ролі: роль унікальна, а спільна
/// тестова база тримає довідники багатьох тестів.
/// </remarks>
public sealed record FlertRegistryCodes(string Stream, string Case, string Composition, string Component)
{
    /// <summary>Шукати довідники за системною роллю й позначати нею створені (робочі довідники).</summary>
    public bool ByRole { get; init; }

    /// <summary>
    /// Форма результату джерела складу: колонки й компоненти (no-hardcode-sources AC-3). Провізія додає в довідник
    /// компонентів усі <see cref="FlertSourceColumns.Components"/>, зіставлення читає за нею знімок.
    /// </summary>
    public FlertSourceColumns Columns { get; init; } = FlertSourceColumns.Default;

    /// <summary>Робочі довідники: ролі складу газу, коди для створення — з налаштувань.</summary>
    /// <param name="configuration">Налаштування.</param>
    public static FlertRegistryCodes FromConfiguration(IConfiguration configuration) => new(
        SystemRegistryCodes.For(configuration, FlertCompositionSchema.StreamRole),
        SystemRegistryCodes.For(configuration, FlertCompositionSchema.CaseRole),
        SystemRegistryCodes.For(configuration, FlertCompositionSchema.CompositionRole),
        SystemRegistryCodes.For(configuration, FlertCompositionSchema.ComponentRole))
    {
        ByRole = true,
        Columns = FlertSourceColumns.From(key => configuration[key]),
    };

    /// <summary>Роль для пошуку; <c>null</c> — тестові коди (пошук за кодом).</summary>
    /// <param name="role">Роль.</param>
    public string? Role(string role) => ByRole ? role : null;
}

/// <summary>Довідники дзеркала, готові до запису.</summary>
/// <param name="Stream">Потоки.</param>
/// <param name="Case">Кейси.</param>
/// <param name="Composition">Рядки складу.</param>
/// <param name="Component">Компоненти.</param>
/// <param name="Created">Коди довідників, створених цим викликом.</param>
/// <param name="ComponentsAdded">Коди компонентів, доданих цим викликом.</param>
/// <param name="Problems">Чому дзеркало писати не можна (несумісний наявний довідник); порожньо — можна.</param>
/// <param name="Warnings">Що варто знати (колишнє дзеркало <c>External</c> перейшло у власність ECR).</param>
public sealed record FlertRegistrySet(
    RegistryDef? Stream,
    RegistryDef? Case,
    RegistryDef? Composition,
    RegistryDef? Component,
    IReadOnlyList<string> Created,
    IReadOnlyList<string> ComponentsAdded,
    IReadOnlyList<string> Problems,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Довідники складу газу <c>STREAM</c> → <c>STREAM_CASE</c> → <c>GAS_COMPOSITION</c> і <c>COMPONENT</c> за
/// FEATURE-REGISTRY-TABLES §11.4 з правилом <c>SUM_100</c>, якщо їх немає (<c>D-476</c> F0; власник — ECR, D-610).
/// </summary>
/// <remarks>
/// ⛔ Не <c>seed/features/*.sql</c>: файл сіду фічі несе лише рядки інтерфейсу, а довідники заводить код
/// (той самий принцип, що <c>ProvisionAirLimitsHandler.EnsureAreaRegistryAsync</c>). Міграції не потрібно.
/// <para>
/// ⚠ D-610 (людина 24.11): власник складу — ECR. Довідники заводяться <see cref="RegistrySourceKind.Local"/>; ручні
/// правки загальними редакторами однаково відхиляються (<c>ExternalRegistryGuard</c> → «сторінка Склад газу»), пише
/// лише сторінка «Склад газу» і разовий імпорт. Колишнє дзеркало <c>External</c> (стенди до D-610) перемикається на
/// <c>Local</c> рядком журналу структури (<see cref="AdoptOperation"/>).
/// </para>
/// <para>
/// ⚠ Ідемпотентно і НЕ руйнівно: у наявному довіднику лише перевіряються поля потрібного типу (несумісний —
/// <see cref="FlertRegistrySet.Problems"/>, не пишеться нічого); додаються лише необов'язкові поля, що з'явилися пізніше.
/// У <c>COMPONENT</c> додаються ВІДСУТНІ коди компонентів FLERT, наявні записи не чіпаються.
/// </para>
/// <para>
/// ⚠ Автор — поточний користувач області (людина на сторінці або <c>svc-integration</c> задачі імпорту); кожен
/// створений довідник — рядок <c>aud.StructureChange</c> (<c>ProvisionFlert</c>). Виклик — усередині транзакції.
/// </para>
/// <para>
/// ⚠ Відхилення від §11.4 (див. <see cref="FlertCompositionSchema"/>): <c>STREAM_CASE.STREAM</c> — посилання, а не
/// композиція (кейс темпоральний); поля <c>MW</c>/<c>N_C</c>/<c>N_S</c> компонента НЕ обов'язкові: значення бібліотеки
/// HYSYS — факт замовника (§11.4, <c>R-27</c>), їх вносить адміністратор або імпорт Add Stream.
/// </para>
/// </remarks>
public sealed class FlertRegistryProvisioner(
    EcrDbContext db, IUnitOfWork uow, IClock clock, IAuditWriter audit, Application.Common.ICurrentUser currentUser)
{
    /// <summary>Операція рядка <c>aud.StructureChange</c> створеного довідника.</summary>
public const string ProvisionOperation = "ProvisionFlert";

    /// <summary>Операція рядка <c>aud.StructureChange</c>: колишнє дзеркало перейшло у власність ECR (D-610).</summary>
    public const string AdoptOperation = "AdoptGasComposition";

    private static readonly (string Code, string En, string Ru, CellDataType Type, bool Required)[] StreamFields =
    [
        (FlertCompositionSchema.StreamLegacyId, "Source stream Id", "Id потока источника", CellDataType.Int, true),
        (FlertCompositionSchema.StreamNumber, "Stream number", "Номер потока", CellDataType.String, false),
        (FlertCompositionSchema.StreamName, "Name", "Название", CellDataType.String, false),
        (FlertCompositionSchema.StreamIsOnshore, "Onshore", "Суша", CellDataType.Bool, false),
        (FlertCompositionSchema.StreamIsSour, "Sour", "Кислый", CellDataType.Bool, false),
        (FlertCompositionSchema.StreamIsHmb, "HMB stream", "Поток HMB", CellDataType.Bool, false),
        (FlertCompositionSchema.StreamHmbDoc, "HMB document", "Документ HMB", CellDataType.String, false),
        (FlertCompositionSchema.StreamGroup, "Group", "Группа", CellDataType.Int, false),
        (FlertCompositionSchema.StreamExcludeInList, "Hidden in lists", "Скрыт в списках", CellDataType.Bool, false),
    ];

    private static readonly (string Code, string En, string Ru, CellDataType Type, bool Required)[] CaseFields =
    [
        (FlertCompositionSchema.CaseStream, "Stream", "Поток", CellDataType.Lookup, true),
        (FlertCompositionSchema.CaseName, "Case", "Кейс", CellDataType.String, true),
        (FlertCompositionSchema.CaseTemperature, "T, °C", "T, °C", CellDataType.Decimal, false),
        (FlertCompositionSchema.CaseDensityOp, "ρ op (HYSYS)", "ρ раб. (HYSYS)", CellDataType.Decimal, false),
        (FlertCompositionSchema.CaseMwHysys, "MW (HYSYS)", "MW (HYSYS)", CellDataType.Decimal, false),
        (FlertCompositionSchema.CaseZ, "Z", "Z", CellDataType.Decimal, false),
        (FlertCompositionSchema.CaseRuleParse, "Source rule", "Правило источника", CellDataType.String, false),
        (FlertCompositionSchema.CaseLegacyTypeId, "Source case Id", "Id кейса источника", CellDataType.Int, false),
        (FlertCompositionSchema.CaseLegacyCompositionId, "Source composition Id", "Id состава источника", CellDataType.Int, false),
        (FlertCompositionSchema.CaseNoComposition, "No composition", "Нет состава", CellDataType.Bool, false),
        (FlertCompositionSchema.CaseFlertAliases, "Source alias values", "Значения дублей источника", CellDataType.String, false),
    ];

    /// <summary>
    /// Поля, що з'явилися після першого випуску дзеркала (D-610): у наявному довіднику їх ДОДАЄ провізія (необов'язкові,
    /// нічого не ламають), а не відмовляє як на несумісність.
    /// </summary>
    private static readonly HashSet<string> AddedLaterFields = new(StringComparer.Ordinal) { FlertCompositionSchema.CaseFlertAliases };

    private static readonly (string Code, string En, string Ru, CellDataType Type, bool Required)[] CompositionFields =
    [
        (FlertCompositionSchema.RowCase, "Case", "Кейс", CellDataType.Lookup, true),
        (FlertCompositionSchema.RowComponent, "Component", "Компонент", CellDataType.Lookup, true),
        (FlertCompositionSchema.RowMolPct, "mol %", "мол. %", CellDataType.Decimal, true),
    ];

    private static readonly (string Code, string En, string Ru, CellDataType Type, bool Required)[] ComponentFields =
    [
        (FlertCompositionSchema.ComponentFormula, "Formula", "Формула", CellDataType.String, false),
        (FlertCompositionSchema.ComponentHysysName, "HYSYS / source column", "Имя HYSYS / колонки источника", CellDataType.String, false),
        (FlertCompositionSchema.ComponentMolarMass, "Molar mass, g/mol", "Молярная масса, г/моль", CellDataType.Decimal, false),
        ("N_C", "Carbon atoms", "Атомов C", CellDataType.Int, false),
        ("N_H", "Hydrogen atoms", "Атомов H", CellDataType.Int, false),
        ("N_S", "Sulphur atoms", "Атомов S", CellDataType.Int, false),
        ("LHV", "LHV, MJ/Sm³", "НТС, МДж/ст.м³", CellDataType.Decimal, false),
        ("SOURCE", "Source of MW / LHV", "Источник MW / НТС", CellDataType.String, false),
        (FlertCompositionSchema.ComponentGroup, "Group", "Группа", CellDataType.String, false),
    ];

    /// <summary>Codes of the fields this provisioning creates in the gas composition registry of a role.</summary>
    /// <param name="role">System role.</param>
    internal static IEnumerable<string> FieldCodes(string role)
        => (role == FlertCompositionSchema.StreamRole ? StreamFields
                : role == FlertCompositionSchema.CaseRole ? CaseFields
                : role == FlertCompositionSchema.CompositionRole ? CompositionFields
                : ComponentFields)
            .Select(f => f.Code);

    /// <summary>Заводить відсутні довідники й компоненти; наявні лише перевіряє.</summary>
    /// <param name="codes">Коди довідників.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<FlertRegistrySet> EnsureAsync(FlertRegistryCodes codes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(codes);

        var userId = currentUser.UserId
                     ?? throw new InvalidOperationException("Gas composition registry provisioning without an author (svc-integration).");
        var created = new List<string>();
        var problems = new List<string>();
        var warnings = new List<string>();

        var component = await FindAsync(codes.Component, codes.Role(FlertCompositionSchema.ComponentRole), ct).ConfigureAwait(false);
        if (component is null)
        {
            component = await CreateAsync(codes.Component, "Gas components", "Компоненты газа", isTemporal: false,
                RegistrySourceKind.Local, ComponentFields, _ => null, userId, ct).ConfigureAwait(false);
            await MarkRoleAsync(component, codes.Role(FlertCompositionSchema.ComponentRole), ct).ConfigureAwait(false);
            created.Add(component.Code);
        }

        var stream = await FindAsync(codes.Stream, codes.Role(FlertCompositionSchema.StreamRole), ct).ConfigureAwait(false);
        if (stream is null)
        {
            stream = await CreateAsync(codes.Stream, "Gas streams", "Потоки газа", isTemporal: false,
                RegistrySourceKind.Local, StreamFields, _ => null, userId, ct).ConfigureAwait(false);
            await AddKeyAsync(stream, "BY_LEGACY_ID", "By source Id", isPrimary: false,
                [FlertCompositionSchema.StreamLegacyId], userId, ct).ConfigureAwait(false);
            await MarkRoleAsync(stream, codes.Role(FlertCompositionSchema.StreamRole), ct).ConfigureAwait(false);
            created.Add(stream.Code);
        }
        else
        {
            await AdoptAsync(stream, StreamFields, problems, warnings, userId, ct).ConfigureAwait(false);
        }

        var @case = await FindAsync(codes.Case, codes.Role(FlertCompositionSchema.CaseRole), ct).ConfigureAwait(false);
        var caseCreated = false;
        if (@case is null)
        {
            var streamId = stream.Id;
            @case = await CreateAsync(codes.Case, "Gas stream cases", "Кейсы потоков газа", isTemporal: true,
                RegistrySourceKind.Local, CaseFields,
                f => f == FlertCompositionSchema.CaseStream ? (streamId, false) : null, userId, ct).ConfigureAwait(false);
            await AddKeyAsync(@case, "PK", "Stream + case", isPrimary: true,
                [FlertCompositionSchema.CaseStream, FlertCompositionSchema.CaseName], userId, ct).ConfigureAwait(false);
            await MarkRoleAsync(@case, codes.Role(FlertCompositionSchema.CaseRole), ct).ConfigureAwait(false);
            created.Add(@case.Code);
            caseCreated = true;
        }
        else
        {
            await AdoptAsync(@case, CaseFields, problems, warnings, userId, ct).ConfigureAwait(false);
        }

        var composition = await FindAsync(codes.Composition, codes.Role(FlertCompositionSchema.CompositionRole), ct).ConfigureAwait(false);
        if (composition is null)
        {
            var caseId = @case.Id;
            var componentId = component.Id;
            composition = await CreateAsync(codes.Composition, "Gas composition", "Состав газа", isTemporal: false,
                RegistrySourceKind.Local, CompositionFields,
                f => f switch
                {
                    FlertCompositionSchema.RowCase => (caseId, true),
                    FlertCompositionSchema.RowComponent => (componentId, false),
                    _ => null,
                },
                userId, ct).ConfigureAwait(false);
            await AddKeyAsync(composition, "PK", "Case + component", isPrimary: true,
                [FlertCompositionSchema.RowCase, FlertCompositionSchema.RowComponent], userId, ct).ConfigureAwait(false);
            await MarkRoleAsync(composition, codes.Role(FlertCompositionSchema.CompositionRole), ct).ConfigureAwait(false);
            created.Add(composition.Code);
        }
        else
        {
            await AdoptAsync(composition, CompositionFields, problems, warnings, userId, ct).ConfigureAwait(false);
        }

        if (caseCreated)
        {
            // Правило — після складу: вираз шаблону називає дочірній довідник.
            await AddSum100Async(@case, composition.Code, ct).ConfigureAwait(false);
        }

        var added = await EnsureComponentsAsync(component, codes.Columns.Components, userId, ct).ConfigureAwait(false);
        await EnsureGroupsAsync(component, userId, ct).ConfigureAwait(false);

        foreach (var code in created)
        {
            var def = new[] { component, stream, @case, composition }.First(d => d.Code == code);
            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    clock.UtcNow,
                    TemplateVersionId: 0,
                    EntityType: "cfg.RegistryDef",
                    EntityId: def.Id,
                    ChangeClass.Guarded,
                    ProvisionOperation,
                    OldJson: null,
                    NewJson: JsonSerializer.Serialize(new { registry = def.Code, sourceKind = def.SourceKind.ToString(), isTemporal = def.IsTemporal }),
                    ChangeReason: StoredMessage.Encode("audit.reason.flertMirrorProvisioned"),
                    userId,
                    currentUser.CorrelationId),
                ct).ConfigureAwait(false);
        }

        return new FlertRegistrySet(stream, @case, composition, component, created, added, problems, warnings);
    }

    /// <summary>
    /// ✎ no-hardcode-templates PR7: довідник із системною роллю; <paramref name="role"/> <c>null</c> — за кодом (тестові
    /// довідники). Довідник із кодом для створення, але без ролі (заведений до ролей), отримує роль тут же.
    /// </summary>
    /// <param name="code">Код для створення (і пошуку, якщо ролі немає).</param>
    /// <param name="role">Роль; <c>null</c> — шукати за кодом.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="InvalidOperationException">Код зайнятий довідником з іншою роллю.</exception>
    internal async Task<RegistryDef?> FindAsync(string code, string? role, CancellationToken ct)
    {
        if (role is null)
        {
            return await FindAsync(code, ct).ConfigureAwait(false);
        }

        var byRole = await db.RegistryDefs
            .Include(d => d.Fields)
            .FirstOrDefaultAsync(d => d.SystemRole == role, ct)
            .ConfigureAwait(false);
        if (byRole is not null)
        {
            return byRole;
        }

        var byCode = await FindAsync(code, ct).ConfigureAwait(false);
        if (byCode is null)
        {
            return null;
        }

        if (byCode.SystemRole is not null)
        {
            throw new InvalidOperationException(
                $"Registry '{code}' has role '{byCode.SystemRole}', not '{role}': set a different code in {SystemRegistryCodes.Section}.");
        }

        await MarkRoleAsync(byCode, role, ct).ConfigureAwait(false);
        return byCode;
    }

    /// <summary>Позначає довідник системною роллю (<c>null</c> — нічого: тестові довідники без ролі).</summary>
    /// <param name="def">Довідник.</param>
    /// <param name="role">Роль.</param>
    /// <param name="ct">Скасування.</param>
    internal async Task MarkRoleAsync(RegistryDef def, string? role, CancellationToken ct)
    {
        if (role is null || def.SystemRole == role)
        {
            return;
        }

        def.AssignSystemRole(role);
        await uow.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// ✎ no-hardcode-templates PR7: поле <see cref="FlertCompositionSchema.ComponentGroup"/> довідника компонентів (у
    /// наявному — додається) і початкові групи там, де значення немає; правку адміністратора не перетирає.
    /// </summary>
    private async Task EnsureGroupsAsync(RegistryDef component, int userId, CancellationToken ct)
    {
        var field = component.Fields.FirstOrDefault(f => f.Code == FlertCompositionSchema.ComponentGroup);
        if (field is null)
        {
            var ordinal = component.Fields.Count == 0 ? 1 : component.Fields.Max(f => f.Ordinal) + 1;
            field = new RegistryFieldDef(
                component.Id, EcrCode.Create(FlertCompositionSchema.ComponentGroup), Text("Group", "Группа"), CellDataType.String, ordinal);
            field.Update(Text("Group", "Группа"), ordinal, false);
            db.RegistryFieldDefs.Add(field);
            component.BumpDefinitionVersion();
            component.MarkDefinitionUpdated(userId, clock.UtcNow);
            await uow.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        else if (field.DataType != CellDataType.String)
        {
            return;
        }

        var fieldId = field.Id;
        var missing = await db.RegistryEntries
            .Where(e => e.RegistryDefId == component.Id
                        && !db.RegistryValues.Any(v => v.RegistryEntryId == e.Id && v.RegistryFieldDefId == fieldId))
            .Select(e => new { e.Id, e.Code })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        foreach (var entry in missing)
        {
            if (FlertCompositionSchema.InitialGroups.TryGetValue(entry.Code, out var group))
            {
                var value = new RegistryValue(entry.Id, fieldId);
                value.Set(CellDataType.String, group, null);
                value.MarkChangedBy(userId);
                db.RegistryValues.Add(value);
            }
        }

        await uow.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    internal async Task<RegistryDef?> FindAsync(string code, CancellationToken ct)
        => await db.RegistryDefs
            .Include(d => d.Fields)
            .FirstOrDefaultAsync(d => d.Code == code, ct)
            .ConfigureAwait(false);

    internal async Task<RegistryDef> CreateAsync(
        string code,
        string en,
        string ru,
        bool isTemporal,
        RegistrySourceKind sourceKind,
        (string Code, string En, string Ru, CellDataType Type, bool Required)[] fields,
        Func<string, (int Target, bool Composition)?> lookup,
        int userId,
        CancellationToken ct)
    {
        var def = new RegistryDef(EcrCode.Create(code), Text(en, ru), isTemporal);
        def.SwitchSource(sourceKind);
        def.UseCodeMode(RegistryCodeMode.Manual);
        def.MarkDefinitionUpdated(userId, clock.UtcNow);
        db.RegistryDefs.Add(def);
        await uow.SaveChangesAsync(ct).ConfigureAwait(false);

        var ordinal = 1;
        foreach (var (fieldCode, fieldEn, fieldRu, type, required) in fields)
        {
            var field = new RegistryFieldDef(def.Id, EcrCode.Create(fieldCode), Text(fieldEn, fieldRu), type, ordinal);
            field.Update(Text(fieldEn, fieldRu), ordinal, required);
            if (lookup(fieldCode) is { } target)
            {
                field.PointTo(target.Target);
                if (target.Composition)
                {
                    field.ComposeInto(ParentDeletePolicy.Cascade);
                }
            }

            db.RegistryFieldDefs.Add(field);
            ordinal++;
        }

        await uow.SaveChangesAsync(ct).ConfigureAwait(false);
        return (await FindAsync(code, ct).ConfigureAwait(false))!;
    }

    internal async Task AddKeyAsync(
        RegistryDef def, string code, string name, bool isPrimary, string[] fieldCodes, int userId, CancellationToken ct)
    {
        var fields = fieldCodes.Select(f => def.Fields.Single(x => x.Code == f)).ToList();
        db.RegistryKeyDefs.Add(new RegistryKeyDef(
            def.Id, EcrCode.Create(code), Text(name, name), fields, isPrimary, ignoreCase: true, userId, clock.UtcNow));
        await uow.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private async Task AddSum100Async(RegistryDef @case, string compositionCode, CancellationToken ct)
    {
        const decimal target = 100m;
        const decimal tolerance = 0.5m;
        var parameters = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [RegistryRuleTemplates.TemplateParameter] = RegistryRuleTemplates.ChildSum,
            [RegistryRuleTemplates.ChildParameter] = compositionCode,
            [RegistryRuleTemplates.FieldParameter] = FlertCompositionSchema.RowMolPct,
            [RegistryRuleTemplates.TargetParameter] = target,
            [RegistryRuleTemplates.ToleranceParameter] = tolerance,
        });

        db.RegistryRuleDefs.Add(new RegistryRuleDef(
            @case.Id,
            EcrCode.Create(FlertCompositionSchema.Sum100Rule),
            RegistryRuleKind.Expression,
            RegistryRuleTemplates.ChildSumExpression(
                compositionCode, FlertCompositionSchema.RowCase, FlertCompositionSchema.RowMolPct, target, tolerance),
            ValidationSeverity.Warning,
            // No number: the tolerance can be changed, and the text would stay.
            Text("Σ mol % of the composition differs from 100 by more than the rule allows", "Σ мол. % состава отличается от 100 больше, чем допускает правило"),
            parameters));
        await uow.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Відсутні в довіднику компонентів коди форми джерела — з ім'ям колонки в <c>HYSYS_NAME</c>, якщо поле є.</summary>
    private async Task<IReadOnlyList<string>> EnsureComponentsAsync(
        RegistryDef component, IReadOnlyList<string> components, int userId, CancellationToken ct)
    {
        var have = await db.RegistryEntries
            .Where(e => e.RegistryDefId == component.Id)
            .Select(e => e.Code)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var existing = have.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = components.Where(c => !existing.Contains(c)).ToList();
        if (missing.Count == 0)
        {
            return [];
        }

        var hysys = component.Fields.FirstOrDefault(f => f.Code == FlertCompositionSchema.ComponentHysysName && f.DataType == CellDataType.String);
        var nextOrdinal = have.Count + 1;
        var entries = new List<RegistryEntry>();
        foreach (var code in missing)
        {
            var entry = new RegistryEntry(component.Id, EcrCode.Create(code), Text(code, code), userId, clock.UtcNow);
            entry.SetOrdinal(nextOrdinal++);
            db.RegistryEntries.Add(entry);
            entries.Add(entry);
        }

        await uow.SaveChangesAsync(ct).ConfigureAwait(false);

        if (hysys is not null)
        {
            foreach (var entry in entries)
            {
                var value = new RegistryValue(entry.Id, hysys.Id);
                value.Set(CellDataType.String, entry.Code, null);
                value.MarkChangedBy(userId);
                db.RegistryValues.Add(value);
            }

            await uow.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        return missing;
    }

    /// <summary>
    /// Наявний довідник складу: поля, які пишуть імпорт і сторінка «Склад газу», є й мають потрібний тип. Відсутнє поле з
    /// <see cref="AddedLaterFields"/> — додається. Колишнє дзеркало FLERT (<c>External</c>) переходить у власність ECR
    /// (<c>Local</c>, D-610) рядком <c>aud.StructureChange</c> <see cref="AdoptOperation"/>.
    /// </summary>
    private async Task AdoptAsync(
        RegistryDef def,
        (string Code, string En, string Ru, CellDataType Type, bool Required)[] fields,
        List<string> problems,
        List<string> warnings,
        int userId,
        CancellationToken ct)
    {
        var ordinal = def.Fields.Count == 0 ? 1 : def.Fields.Max(f => f.Ordinal) + 1;
        var added = false;
        foreach (var (code, en, ru, type, required) in fields)
        {
            var field = def.Fields.FirstOrDefault(f => string.Equals(f.Code, code, StringComparison.Ordinal));
            if (field is null && AddedLaterFields.Contains(code))
            {
                var created = new RegistryFieldDef(def.Id, EcrCode.Create(code), Text(en, ru), type, ordinal);
                created.Update(Text(en, ru), ordinal++, required);
                db.RegistryFieldDefs.Add(created);
                added = true;
            }
            else if (field is null)
            {
                problems.Add($"{def.Code}.{code}: поля немає");
            }
            else if (field.DataType != type)
            {
                problems.Add(string.Create(CultureInfo.InvariantCulture, $"{def.Code}.{code}: тип {field.DataType}, очікується {type}"));
            }
        }

        var switched = def.SourceKind != RegistrySourceKind.Local;
        if (!switched && !added)
        {
            return;
        }

        var oldKind = def.SourceKind;
        def.SwitchSource(RegistrySourceKind.Local);
        def.BumpDefinitionVersion();
        def.MarkDefinitionUpdated(userId, clock.UtcNow);
        await uow.SaveChangesAsync(ct).ConfigureAwait(false);

        await audit.WriteStructureChangeAsync(
            new StructureChangeRecord(
                clock.UtcNow,
                TemplateVersionId: 0,
                EntityType: "cfg.RegistryDef",
                EntityId: def.Id,
                ChangeClass.Guarded,
                AdoptOperation,
                OldJson: JsonSerializer.Serialize(new { registry = def.Code, sourceKind = oldKind.ToString() }),
                NewJson: JsonSerializer.Serialize(new { registry = def.Code, sourceKind = def.SourceKind.ToString(), addedFields = added }),
                ChangeReason: StoredMessage.Encode("audit.reason.flertGasOwnedByEcr"),
                userId,
                currentUser.CorrelationId),
            ct).ConfigureAwait(false);

        if (switched)
        {
            warnings.Add($"{def.Code}: джерело {oldKind} → Local (власник — ECR, D-610)");
        }

        // Довідник щойно перечитано не буде: у def.Fields нового поля немає, тож читаємо заново.
        await db.Entry(def).Collection(d => d.Fields).LoadAsync(ct).ConfigureAwait(false);
    }

    private static LocalizedText Text(string en, string ru)
        => new(new Dictionary<string, string> { ["en"] = en, ["ru"] = ru });
}
