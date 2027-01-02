using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Entities.Notifications;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Units;
using Ecr.Domain.Entities.Workflow;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Контекст EF Core.</summary>
/// <remarks>
/// ⚠ Кожна таблиця з тригером **зобов'язана** мати
/// <c>.ToTable(t =&gt; t.HasTrigger("..."))</c> у своїй конфігурації. EF Core 7+
/// використовує <c>OUTPUT</c>-клаузу при <c>SaveChanges</c>, і на таблиці з
/// тригером без цього оголошення падає в рантаймі — помилка, яку легко
/// пропустити до першого запису (ТЗ §13.5 п.1).
/// </remarks>
public sealed class EcrDbContext(DbContextOptions<EcrDbContext> options)
    : DbContext(options), IDataProtectionKeyContext
{
    // cfg
    public DbSet<Template> Templates => Set<Template>();
    public DbSet<TemplateVersion> TemplateVersions => Set<TemplateVersion>();
    public DbSet<SheetDef> SheetDefs => Set<SheetDef>();
    public DbSet<TableDef> TableDefs => Set<TableDef>();
    public DbSet<ColumnDef> ColumnDefs => Set<ColumnDef>();
    public DbSet<ColumnHeaderGroupDef> ColumnHeaderGroupDefs => Set<ColumnHeaderGroupDef>();
    public DbSet<HeaderFieldDef> HeaderFieldDefs => Set<HeaderFieldDef>();
    public DbSet<RowDef> RowDefs => Set<RowDef>();
    public DbSet<StyleDef> StyleDefs => Set<StyleDef>();
    public DbSet<ConditionalFormatRule> ConditionalFormatRules => Set<ConditionalFormatRule>();
    public DbSet<FormulaDef> FormulaDefs => Set<FormulaDef>();
    public DbSet<FormulaDependency> FormulaDependencies => Set<FormulaDependency>();
    public DbSet<ValidationRule> ValidationRules => Set<ValidationRule>();
    public DbSet<TableRelationDef> TableRelations => Set<TableRelationDef>();
    public DbSet<PeriodAccessRuleDef> PeriodAccessRules => Set<PeriodAccessRuleDef>();
    public DbSet<SheetGroupRule> SheetGroupRules => Set<SheetGroupRule>();
    public DbSet<RegistryDef> RegistryDefs => Set<RegistryDef>();
    public DbSet<RegistryFieldDef> RegistryFieldDefs => Set<RegistryFieldDef>();
    public DbSet<RegistryRuleDef> RegistryRuleDefs => Set<RegistryRuleDef>();
    public DbSet<RegistryLevelDef> RegistryLevelDefs => Set<RegistryLevelDef>();
    public DbSet<RegistryDefinitionDraft> RegistryDefinitionDrafts => Set<RegistryDefinitionDraft>();

    /// <summary>Складені ключі довідників і їхні частини (FEATURE-REGISTRY-TABLES, RT-01).</summary>
    public DbSet<RegistryKeyDef> RegistryKeyDefs => Set<RegistryKeyDef>();
    public DbSet<RegistryKeyField> RegistryKeyFields => Set<RegistryKeyField>();

    /// <summary>Хто використовує довідник: формули й правила (FEATURE-REGISTRY-TABLES, RT-05).</summary>
    public DbSet<RegistryUse> RegistryUses => Set<RegistryUse>();

    /// <summary>Профілі імпорту довідників (FEATURE-REGISTRY-TABLES, RT-06).</summary>
    public DbSet<RegistryImportProfile> RegistryImportProfiles => Set<RegistryImportProfile>();

    /// <summary>Типи дозволів, їхні таблиці, надбудова полів і прив'язки аркушів (Permits, PM-02).</summary>
    public DbSet<PermitTypeDef> PermitTypeDefs => Set<PermitTypeDef>();
    public DbSet<PermitTypeTable> PermitTypeTables => Set<PermitTypeTable>();

    /// <summary>Gas streams (<c>gas.Stream</c>).</summary>
    public DbSet<Domain.Entities.GasComposition.GasStream> GasStreams => Set<Domain.Entities.GasComposition.GasStream>();

    /// <summary>Cases of gas streams (<c>gas.Case</c>).</summary>
    public DbSet<Domain.Entities.GasComposition.GasCase> GasCases => Set<Domain.Entities.GasComposition.GasCase>();

    /// <summary>Versions of compositions (<c>gas.CompositionVersion</c>).</summary>
    public DbSet<Domain.Entities.GasComposition.GasCompositionVersion> GasCompositionVersions => Set<Domain.Entities.GasComposition.GasCompositionVersion>();

    /// <summary>Shares of components (<c>gas.CompositionValue</c>).</summary>
    public DbSet<Domain.Entities.GasComposition.GasCompositionValue> GasCompositionValues => Set<Domain.Entities.GasComposition.GasCompositionValue>();
    public DbSet<PermitFieldMeta> PermitFieldMetas => Set<PermitFieldMeta>();
    public DbSet<PermitSheetBinding> PermitSheetBindings => Set<PermitSheetBinding>();
    public DbSet<PermitSheetBindingColumn> PermitSheetBindingColumns => Set<PermitSheetBindingColumn>();

    /// <summary>Групи типів дозволів і їхній склад (Permits, PRMG).</summary>
    public DbSet<PermitGroup> PermitGroups => Set<PermitGroup>();
    public DbSet<PermitGroupMember> PermitGroupMembers => Set<PermitGroupMember>();

    public DbSet<CalculationBinding> CalculationBindings => Set<CalculationBinding>();

    /// <summary>R4: the bindings approved sheets were approved with.</summary>
    public DbSet<ApprovedBindingSet> ApprovedBindingSets => Set<ApprovedBindingSet>();
    public DbSet<ApprovedBindingSetItem> ApprovedBindingSetItems => Set<ApprovedBindingSetItem>();

    // uom
    public DbSet<Dimension> Dimensions => Set<Dimension>();
    public DbSet<Unit> Units => Set<Unit>();
    public DbSet<UnitConversion> UnitConversions => Set<UnitConversion>();

    // dic
    public DbSet<RegistryEntry> RegistryEntries => Set<RegistryEntry>();
    public DbSet<RegistryValue> RegistryValues => Set<RegistryValue>();
    public DbSet<RegistryEntryLink> RegistryEntryLinks => Set<RegistryEntryLink>();
    public DbSet<RegistryExternalKey> RegistryExternalKeys => Set<RegistryExternalKey>();

    /// <summary>Похідні рядки унікальності ключів (RT-01); пише лише служба ключів.</summary>
    public DbSet<RegistryEntryKey> RegistryEntryKeys => Set<RegistryEntryKey>();

    // doc
    public DbSet<Project> Projects => Set<Project>();

    /// <summary>Часова шкала версій шаблону проєкту (RPT-STABLE Part B).</summary>
    public DbSet<ProjectTemplateVersion> ProjectTemplateVersions => Set<ProjectTemplateVersion>();

    /// <summary>Збережена мапа перейменування колонок між версіями (RPT-STABLE Part B).</summary>
    public DbSet<ColumnRename> ColumnRenames => Set<ColumnRename>();

    /// <summary>✎ B127: проєкти, переноси яких застосували перейменування колонок.</summary>
    public DbSet<ColumnRenameProject> ColumnRenameProjects => Set<ColumnRenameProject>();

    /// <summary>Звітні набори (вʼюхи <c>rpt.ds_*</c> з мапінгом таблиць шаблону).</summary>
    public DbSet<Ecr.Domain.Entities.ReportDatasets.ReportDataset> ReportDatasets => Set<Ecr.Domain.Entities.ReportDatasets.ReportDataset>();
    public DbSet<Ecr.Domain.Entities.ReportDatasets.ReportDatasetRevision> ReportDatasetRevisions => Set<Ecr.Domain.Entities.ReportDatasets.ReportDatasetRevision>();
    public DbSet<Ecr.Domain.Entities.ReportDatasets.ReportDatasetColumn> ReportDatasetColumns => Set<Ecr.Domain.Entities.ReportDatasets.ReportDatasetColumn>();
    public DbSet<Ecr.Domain.Entities.ReportDatasets.ReportDatasetSource> ReportDatasetSources => Set<Ecr.Domain.Entities.ReportDatasets.ReportDatasetSource>();
    public DbSet<Ecr.Domain.Entities.ReportDatasets.ReportDatasetMap> ReportDatasetMaps => Set<Ecr.Domain.Entities.ReportDatasets.ReportDatasetMap>();

    /// <summary>
    /// Версія шаблону проєкту за період (SQL: <c>doc.fn_VersionOf</c>) — для запитів-приєднань. Поза запитом кидає.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="periodKey">Період.</param>
    public static int VersionOf(int projectId, int periodKey)
        => throw new NotSupportedException("EcrDbContext.VersionOf can be called only inside a LINQ query.");

    /// <summary>
    /// Текст великими літерами (SQL: <c>UPPER</c>) — для двійкового пошуку ASCII-назви без регістру (b25: мовний
    /// <c>LIKE '%…%'</c> по формулах у 14 разів дорожчий). Поза запитом кидає.
    /// </summary>
    /// <param name="text">Текст.</param>
    public static string SqlUpper(string text)
        => throw new NotSupportedException("EcrDbContext.SqlUpper can be called only inside a LINQ query.");

    /// <summary>Шаблони проєкту з чинною версією кожного (B74 PT01).</summary>
    public DbSet<ProjectTemplate> ProjectTemplates => Set<ProjectTemplate>();

    /// <summary>✎ project-window (M1): журнал зміни зміщення вікна проєкту.</summary>
    public DbSet<ProjectWindowChange> ProjectWindowChanges => Set<ProjectWindowChange>();

    /// <summary>✎ project-window (M3): стан переходу проєкту на наступний рік.</summary>
    public DbSet<ProjectRollover> ProjectRollovers => Set<ProjectRollover>();

    /// <summary>Псевдоніми аргументів методологій на місячні колонки (Land-year L0, таблиця з PT01).</summary>
    public DbSet<MonthInputAlias> MonthInputAliases => Set<MonthInputAlias>();

    /// <summary>
    /// Версія шаблону <paramref name="templateId"/> проєкту за період (SQL: <c>doc.fn_TemplateVersionOf</c>, B74 PT01) —
    /// для запитів-приєднань. Поза запитом кидає.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="templateId">Шаблон.</param>
    /// <param name="periodKey">Період.</param>
    public static int TemplateVersionOf(int projectId, int templateId, int periodKey)
        => throw new NotSupportedException("EcrDbContext.TemplateVersionOf can be called only inside a LINQ query.");

    public DbSet<PeriodPolicy> PeriodPolicies => Set<PeriodPolicy>();
    public DbSet<Period> Periods => Set<Period>();
    public DbSet<Document> Documents => Set<Document>();
    public DbSet<DocumentSheet> DocumentSheets => Set<DocumentSheet>();
    public DbSet<TableInstance> TableInstances => Set<TableInstance>();
    public DbSet<TableRow> TableRows => Set<TableRow>();
    public DbSet<CellValue> CellValues => Set<CellValue>();

    /// <summary>Користувацька заливка/колір тексту/жирність комірок (CELL-STYLE L3b).</summary>
    public DbSet<CellStyle> CellStyles => Set<CellStyle>();

    /// <summary>✎ D-461: позначки «ручне значення замість формули».</summary>
    public DbSet<CellFormulaOverride> CellFormulaOverrides => Set<CellFormulaOverride>();
    public DbSet<DocumentHeaderValue> DocumentHeaderValues => Set<DocumentHeaderValue>();

    /// <summary>Передачі зрізу документа виконавцям (EA-1): зріз, ексклюзивність, стан валідації.</summary>
    public DbSet<EditAssignment> EditAssignments => Set<EditAssignment>();

    /// <summary>Закритий місяць, відкритий для ОДНОГО документа (приймальна 08.11 (i)).</summary>
    public DbSet<DocumentPeriodReopen> DocumentPeriodReopens => Set<DocumentPeriodReopen>();

    /// <summary>F384: a person works in the documents of an owner in their place for some days.</summary>
    public DbSet<OwnerStandIn> OwnerStandIns => Set<OwnerStandIn>();

    /// <summary>F384: the documents chosen in an entry of <see cref="OwnerStandIns"/>.</summary>
    public DbSet<OwnerStandInDocument> OwnerStandInDocuments => Set<OwnerStandInDocument>();

    /// <summary>✎ project-window (етап 7, §10.2): аркуш (документ) знято з очікування за період (рік) — «не подається».</summary>
    public DbSet<SheetPeriodWaiver> SheetPeriodWaivers => Set<SheetPeriodWaiver>();

    /// <summary>✎ B75: блокування рядків таблиці документа на проміжок дат.</summary>
    public DbSet<RowLock> RowLocks => Set<RowLock>();

    /// <summary>Feature (j): later permits «from date» of a row's permit cell or of a header field.</summary>
    public DbSet<PermitSegment> PermitSegments => Set<PermitSegment>();

    /// <summary>Feature (j): parts of a month value split between permits.</summary>
    public DbSet<CellPermitPart> CellPermitParts => Set<CellPermitPart>();

    /// <summary>Виконавці передач із власним станом Передано/Заповнено/Повернуто (EA-1).</summary>
    public DbSet<EditAssignmentRecipient> EditAssignmentRecipients => Set<EditAssignmentRecipient>();

    /// <summary>Набори виконавців власника (EA-1).</summary>
    public DbSet<EditorSet> EditorSets => Set<EditorSet>();

    /// <summary>Члени наборів виконавців (EA-1).</summary>
    public DbSet<EditorSetMember> EditorSetMembers => Set<EditorSetMember>();

    /// <summary>Повідомлення чатів таблиць документів (TC).</summary>
    public DbSet<TableDiscussionMessage> TableDiscussionMessages => Set<TableDiscussionMessage>();

    /// <summary>Зведення чатів таблиць: ревізія, лічильник, останнє повідомлення (TC).</summary>
    public DbSet<TableDiscussionState> TableDiscussions => Set<TableDiscussionState>();

    /// <summary>Позначки «прочитано до» чатів таблиць (TC).</summary>
    public DbSet<TableDiscussionRead> TableDiscussionReads => Set<TableDiscussionRead>();

    /// <summary>Згадки в чатах таблиць (TC).</summary>
    public DbSet<TableDiscussionMention> TableDiscussionMentions => Set<TableDiscussionMention>();

    // sec
    public DbSet<User> Users => Set<User>();
    public DbSet<Role> Roles => Set<Role>();
    public DbSet<Permission> Permissions => Set<Permission>();
    public DbSet<RoleAssignment> RoleAssignments => Set<RoleAssignment>();
    public DbSet<ResourceGrant> ResourceGrants => Set<ResourceGrant>();
    public DbSet<PasswordPolicy> PasswordPolicies => Set<PasswordPolicy>();
    public DbSet<RolePermission> RolePermissions => Set<RolePermission>();
    public DbSet<LoginAttempt> LoginAttempts => Set<LoginAttempt>();

    /// <summary>Відкликані сеанси входу (PT2-1).</summary>
    public DbSet<RevokedSession> RevokedSessions => Set<RevokedSession>();
    public DbSet<UserPreference> UserPreferences => Set<UserPreference>();

    // wf
    public DbSet<ApprovalRoute> ApprovalRoutes => Set<ApprovalRoute>();
    public DbSet<ApprovalStep> ApprovalSteps => Set<ApprovalStep>();
    public DbSet<ApprovalState> ApprovalStates => Set<ApprovalState>();
    public DbSet<ApprovedHiddenRow> ApprovedHiddenRows => Set<ApprovedHiddenRow>();
    public DbSet<ApprovedLateColumn> ApprovedLateColumns => Set<ApprovedLateColumn>();
    public DbSet<ApprovalEvent> ApprovalEvents => Set<ApprovalEvent>();
    public DbSet<ValidationResult> ValidationResults => Set<ValidationResult>();
    public DbSet<SubmissionSnapshot> SubmissionSnapshots => Set<SubmissionSnapshot>();

    // calc
    public DbSet<Methodology> Methodologies => Set<Methodology>();
    public DbSet<MethodologyVersion> MethodologyVersions => Set<MethodologyVersion>();
    public DbSet<MethodologyFormula> MethodologyFormulas => Set<MethodologyFormula>();
    public DbSet<MethodologyConstant> MethodologyConstants => Set<MethodologyConstant>();
    public DbSet<RecalculationApproval> RecalculationApprovals => Set<RecalculationApproval>();

    /// <summary>Тести методології: вхід, очікуваний вихід, допуск (ФВ-13.7).</summary>
    public DbSet<MethodologyTestCaseEntity> MethodologyTestCases => Set<MethodologyTestCaseEntity>();
    public DbSet<MethodologySubstance> MethodologySubstances => Set<MethodologySubstance>();

    /// <summary>Перелік категорій констант версії методології (план CONST-CATEGORY).</summary>
    public DbSet<MethodologyCategory> MethodologyCategories => Set<MethodologyCategory>();
    public DbSet<MethodologyOutput> MethodologyOutputs => Set<MethodologyOutput>();

    /// <summary>Коди таблиць, які читає скрипт версії (MS01).</summary>
    public DbSet<MethodologyReadTable> MethodologyReadTables => Set<MethodologyReadTable>();

    /// <summary>✎ D-568: поля власної таблиці, які читає скрипт версії.</summary>
    public DbSet<MethodologyReadField> MethodologyReadFields => Set<MethodologyReadField>();
    public DbSet<MethodologyRule> MethodologyRules => Set<MethodologyRule>();

    /// <summary>Правило категорії константи версії — вираз «рядок → ключ категорії» (L-2, <c>calc.CategoryRule</c>).</summary>
    public DbSet<MethodologyCategoryRule> MethodologyCategoryRules => Set<MethodologyCategoryRule>();

    /// <summary>Обов'язкові вхідні колонки — gate перед збереженням клітинки (директива «обов'язкові вхідні колонки методології»).</summary>
    public DbSet<MethodologyRequiredInput> MethodologyRequiredInputs => Set<MethodologyRequiredInput>();

    /// <summary>Чиї формули видно виразам версії через <c>!Name</c> (директива ПК-1 №05, поправка 10).</summary>
    public DbSet<MethodologyImport> MethodologyImports => Set<MethodologyImport>();

    /// <summary>Ребра графа між методологіями: без них порядок перерахунку неповний (`B13` §4.3).</summary>
    public DbSet<MethodologyDependency> MethodologyDependencies => Set<MethodologyDependency>();
    public DbSet<CalculationRun> CalculationRuns => Set<CalculationRun>();
    public DbSet<CalculationResult> CalculationResults => Set<CalculationResult>();
    public DbSet<CalculationInputRow> CalculationInputs => Set<CalculationInputRow>();
    public DbSet<CalculationStep> CalculationSteps => Set<CalculationStep>();

    /// <summary>Поточні проблеми розрахунку (AN-69): лише останній прохід.</summary>
    public DbSet<CalculationIssue> CalculationIssues => Set<CalculationIssue>();

    /// <summary>✎ R3 F2 (AC-8, AC-9): what each run did with each row per methodology (counted / excluded and why).</summary>
    public DbSet<CalculationRowStatus> CalculationRowStatuses => Set<CalculationRowStatus>();

    /// <summary>✎ integ-calc-subject: суб'єкти розрахунку без документа (DESIGN-pi-composition-methodology §4).</summary>
    public DbSet<CalcSubject> CalcSubjects => Set<CalcSubject>();

    /// <summary>✎ integ-calc-subject: стан суб'єкта за період (Open/Approved, останній прогін).</summary>
    public DbSet<CalcSubjectPeriod> CalcSubjectPeriods => Set<CalcSubjectPeriod>();

    /// <summary>✎ integ-calc-pi-1: слоти розпакування потоку.</summary>
    public DbSet<CalcSubjectSlot> CalcSubjectSlots => Set<CalcSubjectSlot>();

    /// <summary>✎ integ-calc-pi-1: правила методології рядка.</summary>
    public DbSet<CalcSubjectMethodologyRule> CalcSubjectMethodologyRules => Set<CalcSubjectMethodologyRule>();

    /// <summary>✎ integ-calc-pi-1: правила дозволу.</summary>
    public DbSet<CalcSubjectPermitRule> CalcSubjectPermitRules => Set<CalcSubjectPermitRule>();

    /// <summary>✎ integ-calc-pi-1: колонки широкого вигляду потоку.</summary>
    public DbSet<CalcSubjectViewColumn> CalcSubjectViewColumns => Set<CalcSubjectViewColumn>();

    /// <summary>✎ integ-calc-pi-1: вхідні рядки потоку.</summary>
    public DbSet<CalcSubjectSourceRow> CalcSubjectSourceRows => Set<CalcSubjectSourceRow>();

    /// <summary>✎ integ-calc-pi-1: стан синку потоку.</summary>
    public DbSet<CalcSubjectSyncState> CalcSubjectSyncStates => Set<CalcSubjectSyncState>();

    /// <summary>✎ integ-calc-pi-1 (людина 10.12): звʼязки потоку з проєктами.</summary>
    public DbSet<CalcSubjectProject> CalcSubjectProjects => Set<CalcSubjectProject>();

    /// <summary>✎ integ-calc-pi-1: фільтри обʼєкта звʼязків потоку з проєктами.</summary>
    public DbSet<CalcSubjectProjectFilter> CalcSubjectProjectFilters => Set<CalcSubjectProjectFilter>();

    /// <summary>✎ project-window (M2, рішення 15-A): проєкт-джерело документів суб'єкта на рік.</summary>
    public DbSet<CalcSubjectSourceProject> CalcSubjectSourceProjects => Set<CalcSubjectSourceProject>();

    /// <summary>✎ project-window (M2, §7.4): розбіжності потоку за місяці без запуску.</summary>
    public DbSet<CalcSubjectIssue> CalcSubjectIssues => Set<CalcSubjectIssue>();

    /// <summary>✎ C-1: поточний стан помилок формул.</summary>
    public DbSet<FormulaError> FormulaErrors => Set<FormulaError>();

    // ext
    public DbSet<DataSource> DataSources => Set<DataSource>();
    public DbSet<SourceEntity> SourceEntities => Set<SourceEntity>();

    /// <summary>✎ integ-source-delete-cascade: кошик видалених з'єднань, сутностей і потоків.</summary>
    public DbSet<SourceDeletion> SourceDeletions => Set<SourceDeletion>();
    public DbSet<EntityFieldMap> EntityFieldMaps => Set<EntityFieldMap>();
    public DbSet<CollectionSchedule> CollectionSchedules => Set<CollectionSchedule>();
    public DbSet<RawDataPoint> RawDataPoints => Set<RawDataPoint>();

    /// <summary>✎ огляд L #1312 MED-2: власники адрес збору (адреса → ID елемента AF).</summary>
    public DbSet<SourceElementKey> SourceElementKeys => Set<SourceElementKey>();
    public DbSet<LegacySheetMapping> LegacySheetMappings => Set<LegacySheetMapping>();
    public DbSet<LegacyTableMapping> LegacyTableMappings => Set<LegacyTableMapping>();
    public DbSet<LegacyRowMapping> LegacyRowMappings => Set<LegacyRowMapping>();
    public DbSet<LegacyColumnMapping> LegacyColumnMappings => Set<LegacyColumnMapping>();

    /// <summary>Прив'язки «атрибут → колонка, вікно = рядок» і їхній провенанс (HSE301 §4.4).</summary>
    public DbSet<RowWindowMap> RowWindowMaps => Set<RowWindowMap>();
    public DbSet<RowWindowSource> RowWindowSources => Set<RowWindowSource>();
    public DbSet<RowWindowValue> RowWindowValues => Set<RowWindowValue>();

    /// <summary>✎ D-603: прив'язки комірок місячних колонок до PI і останні значення PI комірок документів.</summary>
    public DbSet<CellSourceBinding> CellSourceBindings => Set<CellSourceBinding>();
    public DbSet<CellSourceValue> CellSourceValues => Set<CellSourceValue>();

    /// <summary>Automatic values that wait because an approved month shows their cells (<c>ext.WaitingCellValue</c>).</summary>
    public DbSet<WaitingCellValue> WaitingCellValues => Set<WaitingCellValue>();

    /// <summary>The months each set of blockers of these values names (<c>ext.WaitingBlockerMonth</c>).</summary>
    public DbSet<WaitingBlockerMonth> WaitingBlockerMonths => Set<WaitingBlockerMonth>();

    /// <summary>Мапінг подій джерела в динамічну таблицю і зв'язки «подія ↔ рядок» (HSE301 §4.7.3).</summary>
    public DbSet<SourceEventMap> SourceEventMaps => Set<SourceEventMap>();
    public DbSet<SourceEventFieldMap> SourceEventFieldMaps => Set<SourceEventFieldMap>();
    public DbSet<SourceEventValueMap> SourceEventValueMaps => Set<SourceEventValueMap>();
    public DbSet<SourceEventLink> SourceEventLinks => Set<SourceEventLink>();

    /// <summary>D-465: значення атрибутів подій за останнім прочитанням синку (лише зміни).</summary>
    public DbSet<SourceEventAttributeValue> SourceEventAttributeValues => Set<SourceEventAttributeValue>();

    // itg
    public DbSet<CollectionRun> CollectionRuns => Set<CollectionRun>();
    public DbSet<CollectionCoverage> CollectionCoverages => Set<CollectionCoverage>();
    public DbSet<ArchiveRun> ArchiveRuns => Set<ArchiveRun>();
    public DbSet<MaintenanceRun> MaintenanceRuns => Set<MaintenanceRun>();

    /// <summary>Черга сповіщень; доставку виконує NotificationJob (P-13).</summary>
    public DbSet<NotificationOutboxItem> NotificationOutbox => Set<NotificationOutboxItem>();

    /// <summary>integ-recalc-self-heal: recalculation intents written in the change's transaction (<c>itg.RecalcOutbox</c>).</summary>
    public DbSet<RecalcOutboxItem> RecalcOutbox => Set<RecalcOutboxItem>();
    public DbSet<JobProgress> JobProgresses => Set<JobProgress>();

    /// <summary>Who asked for a job (<see cref="JobRequest"/>).</summary>
    public DbSet<JobRequest> JobRequests => Set<JobRequest>();

    /// <summary>Завершені запуски задач — джерело статистики продуктивності.</summary>
    public DbSet<JobRunHistory> JobRunHistory => Set<JobRunHistory>();

    /// <summary>✎ D-582: відкладені постановки Quartz, що чекають старту (див. <see cref="PendingDelayedJob"/>).</summary>
    public DbSet<PendingDelayedJob> PendingDelayedJobs => Set<PendingDelayedJob>();

    /// <summary>✎ integ-recalc-coalesce: довговічні позначки «документ × період треба перерахувати» (<see cref="DocumentRecalcMark"/>).</summary>
    public DbSet<DocumentRecalcMark> DocumentRecalcMarks => Set<DocumentRecalcMark>();

    /// <summary>Позиції відновлюваних сканувань (див. <see cref="ScanCursor"/>).</summary>
    public DbSet<ScanCursor> ScanCursors => Set<ScanCursor>();

    // Сповіщення, налаштовані в застосунку (BE-32): канали й правила — sys_ecr, журнал доставок — itg.
    public DbSet<NotificationChannel> NotificationChannels => Set<NotificationChannel>();
    public DbSet<NotificationRule> NotificationRules => Set<NotificationRule>();
    public DbSet<NotificationChannelRole> NotificationChannelRoles => Set<NotificationChannelRole>();
    public DbSet<SmtpSettings> SmtpSettings => Set<SmtpSettings>();
    public DbSet<NotificationDelivery> NotificationDeliveries => Set<NotificationDelivery>();

    // doc — індекс фільтрів
    public DbSet<DocumentIndexValue> DocumentIndexValues => Set<DocumentIndexValue>();

    /// <summary>
    /// Кільце ключів DataProtection — спільне для всіх інстансів (`MI-01`).
    /// </summary>
    /// <remarks>
    /// ⛔ Реалізація <see cref="IDataProtectionKeyContext"/>, а не «ще одна
    /// таблиця». Без неї ключі лежать у профілі облікового запису процесу:
    /// cookie, видана одним інстансом, для другого — шум (`D-32` не
    /// виконується), а під сервісною обліковкою без завантаженого профілю вони
    /// ефемерні, тобто кожен рестарт служби розлогінює всіх.
    ///
    /// ⚠ Форму таблиці диктує пакет
    /// <c>Microsoft.AspNetCore.DataProtection.EntityFrameworkCore</c> — ми її
    /// не визначаємо. На відміну від <c>dbo.Cache</c>, вона все ж кладеться в
    /// контрактну схему <c>sec</c>: сюди йдуть ключі шифрування сесії, і
    /// таблиця, на яку DBA видає <c>DENY</c> (див. <c>02a-db-schema.md</c> §11),
    /// мусить бути названа в контракті схеми.
    /// </remarks>
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.ApplyConfigurationsFromAssembly(typeof(EcrDbContext).Assembly);

        // ✎ RPT-STABLE Part B: SQL-відповідник `ProjectVersionTimeline.VersionOf` для запитів-приєднань
        // (скалярна функція, створена міграцією; паритет зі C# доводить `ProjectVersionTimelineTests`).
        modelBuilder.HasDbFunction(typeof(EcrDbContext).GetMethod(nameof(VersionOf), [typeof(int), typeof(int)])!)
            .HasSchema("doc").HasName("fn_VersionOf");
        modelBuilder.HasDbFunction(typeof(EcrDbContext).GetMethod(nameof(SqlUpper), [typeof(string)])!)
            .HasName("UPPER").IsBuiltIn();

        // ✎ B74 PT01: та сама шкала, але для пари (проєкт, шаблон); doc.fn_VersionOf — шлях сумісності через неї.
        modelBuilder.HasDbFunction(typeof(EcrDbContext).GetMethod(nameof(TemplateVersionOf), [typeof(int), typeof(int), typeof(int)])!)
            .HasSchema("doc").HasName("fn_TemplateVersionOf");

        // ⚠ Конфігурація тут, а не в `Configurations/`: сутність чужа (її
        // оголошує пакет DataProtection), і єдине, що ми про неї вирішуємо, —
        // де вона лежить. Форму колонок лишаємо за пакетом: `Xml` несе
        // серіалізований елемент кільця ключів, і будь-яка наша межа довжини
        // була б вигаданою. Без цього рядка EF кладе таблицю конвенцією в
        // `dbo.DataProtectionKeys`, і сторож
        // `Міграція_не_створює_таблиць_поза_контрактними_схемами` червоніє —
        // справедливо: таблицю, на яку DBA видає `DENY`, контракт схеми має
        // знати поіменно.
        modelBuilder.Entity<DataProtectionKey>().ToTable("DataProtectionKey", "sec");

        // ⛔ Сім сутностей, у яких розбіжність зі схемою ще не вирішена
        // (`Q-027` для шести, `Q-042` для `RoleAssignment`), свідомо вилучені
        // з моделі.
        //
        // Без цього EF відображає їх КОНВЕНЦІЄЮ: множинне ім'я, схема `dbo` —
        // і міграція створює сім таблиць, яких у `02a-db-schema.md` немає.
        // Це найгірший з можливих станів: у базі з'являється те, чого контракт
        // не описує, а `SchemaValidator` цього не бачить, бо звіряє список
        // міграцій, а не форму схеми.
        //
        // Прив'язати їх до контрактних таблиць зараз теж не можна: у схемі є
        // колонки `NOT NULL`, яких у сутностях немає взагалі
        // (`wf.ApprovalRoute.TemplateVersionId`, `dic.RegistryEntry.Ordinal`),
        // і будь-яке значення для них було б вигаданим.
        //
        // Кожна повернулася в модель на своєму етапі разом із конфігурацією.
        // `wf.ApprovalRoute`, `wf.ApprovalStep` і `sec.RoleAssignment` — на
        // Етапі 3 разом із бракуючими полями (`TemplateVersionId`,
        // `IsOptional`, `ValidFrom`/`ValidTo`); чотири `dic.*` — на Етапі 4
        // (`Ordinal`, `LinkKind`, `DataSourceId`, `ValueNumeric`).
        // **Список порожній.** Тест
        // `Міграція_не_створює_таблиць_поза_контрактними_схемами` стежить, щоб
        // він не наповнювався мовчки знову.

        // ⚠ Каскадне видалення вимкнене скрізь за замовчуванням: у системі
        // діє soft delete (ФВ-7.6), бо на кожен запис хтось посилається —
        // комірки, аудит, формули. Каскад тут означав би тихе зникнення
        // історії разом із довідником.
        // ✎ integ-pi-source-wizard lane 2: крім FK власності (OwnsMany — єдиний: колонки сутності збору). Власний рядок не
        // має історії поза власником, а знімок моделі EF перечитує FK власності як Cascade — Restrict тут давав би вічну
        // «нову міграцію» (PendingModelChangesWarning).
        foreach (var fk in modelBuilder.Model.GetEntityTypes().SelectMany(e => e.GetForeignKeys()).Where(fk => !fk.IsOwnership))
        {
            fk.DeleteBehavior = DeleteBehavior.Restrict;
        }

        // `V-13`: моменти часу читаються з Kind=Utc і йдуть у JSON із «Z»;
        // календарні дати (`ValueDate`) — ні. Класифікація й межа — у
        // `UtcDateTimeColumns`.
        UtcDateTimeColumns.Apply(modelBuilder);

        // Id для партиційованих таблиць беруться з SEQUENCE, а не з IDENTITY:
        // значення потрібне ДО вставки, щоб завантажити TableRow і CellValue
        // одним проходом SqlBulkCopy (B02 §2.3). CACHE 1000 — компроміс між
        // круглими втратами при перезапуску і зверненнями до системних таблиць.
        // ⚠ Кеш задає міграція `WR09SequenceCache` сирим ALTER SEQUENCE: EF
        // Core 10 не має API кешу послідовності, тож у моделі його не видно.
        // Прибереш міграцію — `SequenceCacheTests` почервоніє.
        //
        // Оголошуються лише для SQL Server. Послідовність тут — фізичний
        // об'єкт SQL Server, який читається через sp_sequence_get_range, і в
        // провайдера без послідовностей вона не має ні реалізації, ні сенсу:
        // EF просто падає на CREATE SEQUENCE.
        //
        // ⚠ Другого провайдера в дереві НЕМАЄ. Тут стояло «SQLite, на якому
        // йдуть не-Integration тести» — і це була неправда: `UseSqlite` не мав
        // у `tests/` жодного місця виклику, а посилання на пакет висіло в
        // `Ecr.TestKit.csproj` мертвим. Обидва прибрано. Умова лишається
        // навмисно: вона описує ФІЗИЧНУ межу об'єкта, а не режим тестів.
        if (Database.IsSqlServer())
        {
            modelBuilder.HasSequence<long>("TableInstanceSeq", "doc").StartsAt(1).IncrementsBy(1);
            modelBuilder.HasSequence<long>("TableRowSeq", "doc").StartsAt(1).IncrementsBy(1);

            // ⛔ Послідовності результатів розрахунку НЕ БУЛО, хоча
            // `CalculationResultStore.ReserveResultIdRangeAsync` читає її
            // поіменно через `sp_sequence_get_range`. Відсутність не мала
            // симптому рівно тому, що результат методології не записувався
            // ніколи: прив'язку `cfg.CalculationBinding` не створювало ніщо
            // (директива №09, `W6` §3), тож до цього рядка коду не доходив
            // жоден прогін. Перша ж заведена з нуля методологія падала
            // «Invalid object name 'calc.CalculationResultSeq'» — уже після
            // того, як усі числа пораховані.
            modelBuilder.HasSequence<long>("CalculationResultSeq", "calc").StartsAt(1).IncrementsBy(1);

            // Number of a new gas stream: two people who create streams at once must not get the same one (it was MAX + 1).
            modelBuilder.HasSequence<int>("StreamIdSeq", "gas").StartsAt(1).IncrementsBy(1);

            // ✎ JQ-FIFO (b10): порядок вставки рядка черги — розв'язує рівність AvailableAt у claim (DbJobQueue). DEFAULT ставить
            // база: і сирий INSERT черги, і дзеркало Quartz (EF) отримують значення, не називаючи стовпця.
            modelBuilder.HasSequence<long>("JobProgressEnqueueSeq", "itg").StartsAt(1).IncrementsBy(1);
            modelBuilder.Entity<Domain.Entities.Integration.JobProgress>()
                .Property(x => x.EnqueueSeq)
                .HasDefaultValueSql("NEXT VALUE FOR itg.JobProgressEnqueueSeq");
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Генератор SQL міграцій замінюється ТУТ, а не в DI: контекст будують
    /// і <c>DependencyInjection</c>, і <c>EcrDbContextFactory</c> (<c>dotnet ef
    /// migrations script</c>, яким розгортають прод), і тести. Передперевірка
    /// <c>D148ScalePrecheck</c> мусить бути в SQL кожного з цих шляхів.
    /// </remarks>
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);

        optionsBuilder.ReplaceService<
            Microsoft.EntityFrameworkCore.Migrations.IMigrationsSqlGenerator, EcrMigrationsSqlGenerator>();
    }

    /// <inheritdoc />
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);

        // decimal(34,16) скрізь: точність задається один раз, а не забувається
        // в кожній новій колонці. float і double не використовуються ніде —
        // порядок додавання змінює результат, і звірка з еталоном стає
        // неможливою (D-30).
        //
        // ⚠ Конвенція переводиться ПІСЛЯ міграцій типів і навмисно останньою:
        // усі тринадцять стовпців вимірюваних величин оголошені явно, тож ця
        // зміна не мусить давати жодної нової міграції — і
        // `has-pending-model-changes` після неї це й доводить. Зроби її першою
        // — і кожна наступна міграція несла б фасети, яких ніхто не замовляв.
        //
        // ⚠ 34, а не 28 (`D-148`, пряме рішення людини 2026-09-21). Precision
        // 28 при масштабі 16 лишає 12 цілих розрядів, а множник
        // `MWh → 3 600 000 000` із каталогу одиниць виводить уже 278 МВт·год за
        // цю межу. Ціна названа й не нульова, на відміну від переходу 10 → 16:
        // ширина `decimal` залежить ЛИШЕ від precision, і 28 — межа категорії
        // (20–28 → 13 Б, 29–38 → 17 Б), тобто +4 Б на рядок, +12.4 % розміру
        // `doc.CellValue`.
        //
        // ⚠ Стеля не тут: `System.Decimal` несе 29 значущих цифр, тож при
        // масштабі 16 із бази читається щонайбільше 13 цілих розрядів, а не 18
        // (виміряно; `CellValueScale16Tests` тримає це твердженням).
        configurationBuilder.Properties<decimal>().HavePrecision(34, 16);

        // Локалізований текст — одна колонка nvarchar(max) із JSON (ФВ-2.2).
        // Конвенція, а не налаштування на кожну властивість: інакше перша ж
        // забута сутність ламає побудову моделі.
        configurationBuilder.Properties<Domain.ValueObjects.LocalizedText>()
            .HaveConversion<Configurations.LocalizedTextConverter, Configurations.LocalizedTextComparer>()
            .HaveColumnType("nvarchar(max)");

        // datetime2(3) — мілісекунди. datetime2(7) коштує зайвих байт на
        // ~108 млн рядків і не дає нічого: точніше за мілісекунду тут ніщо
        // не вимірюється.
        configurationBuilder.Properties<DateTime>().HaveColumnType("datetime2(3)");
        configurationBuilder.Properties<DateTimeOffset>().HaveColumnType("datetimeoffset(3)");

        // ⚠ Індекси під зовнішні ключі EF більше не вигадує.
        // Конвенція створила IX_CellValue_TableDefId_ColumnDefId на таблиці в
        // ~108 млн рядків — індекс, якого в 02a-db-schema.md немає і який
        // коштував би гігабайти й уповільнював кожну вставку. Схема — єдине
        // джерело істини про індекси (08-workflow §7): кожен оголошений явно.
        configurationBuilder.Conventions.Remove<ForeignKeyIndexConvention>();
    }
}
