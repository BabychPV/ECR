// src/Ecr.Domain/Entities/Security/PermissionScopes.cs
namespace Ecr.Domain.Entities.Security;

/// <summary>
/// Які функціональні права мають проєкт, а які — ні (ФВ-6.14).
/// </summary>
/// <remarks>
/// ⛔ Роль з областю дії дає свої функціональні права лише в проєктах
/// області (<c>AccessProfile.Has(code, projectId)</c>). Право з цього
/// переліку проєкту НЕ має (безпека, адміністрування, структура шаблонів,
/// довідники, методики, інтеграція, система, огляд усіх проєктів) — роль з
/// областю його не дає НІДЕ: «адміністратор лише проєкту A» над
/// користувачами всієї системи — це адміністратор усієї системи.
///
/// ⚠ Перелік — ГЛОБАЛЬНИХ, а не проєктних: нове право за замовчуванням
/// проєктне, і сторож <c>ProjectPermissionCheckTests</c> вимагатиме
/// перевіряти його з проєктом або явно записати сюди. Хибне «проєктне» дає
/// 403 оператору з областю (видно одразу), хибне «глобальне» — роль з
/// областю мовчки не отримує права, але не розширює доступ.
/// </remarks>
public static class PermissionScopes
{
    /// <summary>Права без проєкту: роль з областю їх не дає.</summary>
    public static readonly IReadOnlySet<string> Global = new HashSet<string>(StringComparer.Ordinal)
    {
        "Security.ManageUsers",
        "Security.ManageRoles",
        "Security.ViewAudit",
        "Security.Simulate",
        "System.ViewHealth",
        "System.RunJob",
        "System.ManageJobSchedules", // ✎ огляд #1307: час фонових задач і вікна викладки — системне налаштування
        "System.ManageLocalization",
        "System.ManageNotifications",
        "Template.View",
        "Template.Edit",
        "Template.Publish",
        "Template.Import", // ✎ 02.12 (TPLPKG): імпорт пакета шаблону — шаблон спільний для всіх проєктів
        "Registry.View",
        "Registry.EditData",
        "Registry.EditDefinition",
        "Registry.Publish",
        "Registry.Delete", // ✎ 29.11 (P-1129-REGDEL): архів і остаточне видалення довідника — довідник спільний для всіх проєктів
        "Permit.EditType",
        "Permit.PublishType",
        "Uom.EditCatalog",
        "Integration.View",
        "Integration.Manage",
        "Integration.EditSchedule",
        "Calculation.EditFormula",
        "Calculation.EditConstant",
        "Calculation.EditRule",
        "Calculation.Publish",
        "Calculation.ManageRequiredInputs",
        "Calculation.ManageSourceBinding", // B80 N1: зв'язки документа-джерела — системне налаштування
        "Calculation.RecalculateApprovedDependents", // B80 N5 (D-554): явний перерахунок і ЗАТВЕРДЖЕНИХ залежних — лише адміністратор
        "Calculation.ReopenSubjectPeriod", // ✎ project-window (етап 4, §7.6): повернення погодженого місяця потоку — суб'єкт проєкту не належить
        "Project.DeleteWithData", // ✎ 25.11: видалення проєкту з усіма даними — роль з областю не стирає проєкт цілком
        "Project.Unarchive", // ✎ project-window (етап 7, P8a): повернення з архіву повертає рік УСІМ проєктам (партиція спільна)
        "Document.AdministerAll", // ✎ P-1130-ADMIN-ALL (AC-44): адміністратор документів — усі проєкти; роль з областю його не дає
        "Report.ViewCampaign",
        "ReportDataset.View", // звітні набори — опис вʼюх для SSRS, спільний для проєктів
        "ReportDataset.Edit",
        "ReportDataset.Publish",
        "ReportDataset.PreviewData",
        "GasComposition.View", // D-NEW: склад газу — довідкові дані розрахунків усієї системи
        "GasComposition.Edit",
    };

    /// <summary>Чи право без проєкту.</summary>
    /// <param name="code">Код права.</param>
    public static bool IsGlobal(string code) => Global.Contains(code);

    /// <summary>
    /// Проєктні права, які дає й роль, звужена аркушами чи періодами (D-214).
    /// </summary>
    /// <remarks>
    /// ⛔ Лише права рівня ДОКУМЕНТА, кожне з яких далі проходить крізь межі
    /// аркуша й періоду: перелік і відкриття документа (<c>Document.View</c>),
    /// вивантаження й завантаження книги (межі читання й рішення про запис на
    /// кожну комірку), повернення аркуша в роботу (рішення на аркуш × період).
    /// Решта проєктних прав (розрахунки, звіти, створення й видалення
    /// документа, керування проєктом і періодами) охоплює ВЕСЬ проєкт — роль
    /// «лише аркуш F1» дала б їх на всі аркуші, тож така роль їх не дає ніде.
    /// Хибно пропущене право видно одразу (403), хибно додане — розширює доступ.
    /// </remarks>
    public static readonly IReadOnlySet<string> Narrowable = new HashSet<string>(StringComparer.Ordinal)
    {
        "Document.View",
        "Document.Export",
        "Document.Import",
        "Document.Reopen",

        // TC: чат таблиці. Рішення про таблицю (аркуш × період) приймає межа читання, а не лише право, тож роль,
        // звужена аркушем, пише/модерує саме в доступних їй таблицях.
        "Document.Discuss",
        "Document.DiscussModerate",

        // ✎ D-461: ручне значення замість формули — рішення про КОМІРКУ, що далі проходить межі аркуша й періоду та
        // грант Write (`EditRules.CanEdit`); роль, звужена аркушем, замінює формули лише там, де їй дозволено писати.
        "Document.OverrideFormula",
    };

    /// <summary>Чи дає право роль, звужена аркушами чи періодами.</summary>
    /// <param name="code">Код права.</param>
    public static bool IsNarrowable(string code) => Narrowable.Contains(code);
}
