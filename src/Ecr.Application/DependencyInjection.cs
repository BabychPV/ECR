using Ecr.Application.Documents;
using Ecr.Application.Templates;
using Ecr.Domain.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Ecr.Application;

/// <summary>Реєстрація use-cases застосунку в контейнері.</summary>
/// <remarks>
/// ⚠ Файла немає ні в дереві `05-skeleton.md` §1, ні в `05c`, але
/// <c>Program.cs</c> (`05h`) викликає <c>AddEcrApplication()</c> — без нього
/// не збирається `Ecr.Api` (Q-015).
///
/// Тут реєструються <b>лише</b> обробники і доменні служби застосунку.
/// Реалізацій портів тут немає і бути не може: вони живуть в
/// <c>Ecr.Infrastructure</c>, і саме ця межа робить застосунок тестованим
/// без бази (`05-skeleton.md` §4).
/// </remarks>
public static class DependencyInjection
{
    /// <summary>Додає обробники use-cases, валідацію і перерахунок.</summary>
    /// <remarks>
    /// ⚠ Реєстрація <b>поіменна</b>, а не скануванням збірки:
    /// <c>Assembly.Load</c> і <c>Activator.CreateInstance</c> за рядком
    /// заборонені архітектурним правилом 8 (tz/03 §3.3). Ціна — цей список
    /// треба доповнювати руками; вигода — список видно, і забутий обробник
    /// падає при старті, а не на першому запиті користувача.
    ///
    /// Рушій виразів з'явився на Етапі 2, тому <c>ValidationEngine</c>,
    /// <c>RecalculationService</c>, <c>PatchCellsHandler</c>,
    /// <c>ValidateDocumentHandler</c> і <c>PublishTemplateVersionHandler</c>
    /// зареєстровані тут. Раніше їх не було саме тому, що в Development
    /// контейнер перевіряється при побудові, і застосунок не стартував би
    /// взагалі (`Q-051`).
    /// </remarks>
    public static IServiceCollection AddEcrApplication(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // Метадані шаблонів (модуль 1.7)
        services.AddScoped<CreateTemplateVersionHandler>();
        services.AddScoped<CloneTemplateVersionHandler>();
        services.AddScoped<GetTemplateStructureHandler>();
        services.AddScoped<Templates.Package.ExportTemplatePackageHandler>(); // пакет шаблону (експорт)
        services.AddScoped<Templates.Package.Import.ImportTemplatePackageHandler>(); // пакет шаблону (план імпорту)
        services.TryAddSingleton(new ReportDatasets.ReportDatasetLimits()); // межі набору; Api підміняє значенням із конфігурації
        services.AddScoped<ReportDatasets.ReportDatasetChecker>(); // звітні набори (вʼюхи rpt.ds_*)
        services.AddScoped<ReportDatasets.ReportDatasetCoverage>();
        services.AddScoped<ReportDatasets.ReportDatasetQueries>();
        services.AddScoped<ReportDatasets.ReportDatasetColumnChainHandler>(); // PI-FLOW-B (D-600): «Показати ланцюг»
        services.AddScoped<DocumentDependencies.MethodologyInputSourcesHandler>(); // PI-FLOW v2: звідки методологія бере дані
        services.AddScoped<ReportDatasets.SaveReportDatasetHandler>();
        services.AddScoped<ReportDatasets.PublishReportDatasetHandler>();
        services.AddScoped<ReportDatasets.PreviewReportDatasetHandler>();
        services.AddScoped<ReportDatasets.ReportDatasetLifecycleHandler>();
        services.AddScoped<Templates.Package.Import.TemplateImportRegistryWriter>(); // пакет шаблону (довідники-залежності)
        services.AddScoped<Templates.Package.Import.TemplateImportPermitWriter>(); // пакет шаблону (типи й групи дозволів)
        services.AddScoped<Templates.SearchColumnDefsHandler>();
        services.AddScoped<GetAccessMatrixHandler>();
        services.AddScoped<Projects.ListPeriodPoliciesHandler>();
        services.AddScoped<Projects.CreatePeriodPolicyHandler>();
        services.AddScoped<Projects.UpdatePeriodPolicyHandler>();
        services.AddScoped<Workflow.GetApprovalRouteHandler>();
        services.AddScoped<Workflow.ReplaceApprovalRouteHandler>();
        services.AddScoped<Workflow.GetScopedApprovalRouteHandler>();
        services.AddScoped<Workflow.ReplaceScopedApprovalRouteHandler>();
        services.AddScoped<Workflow.PreviewApprovalRouteImpactHandler>();
        services.AddScoped<Workflow.ListProjectTemplateRoutesHandler>();
        services.AddScoped<Workflow.ListApproverRolesHandler>();
        services.AddScoped<Security.ListUserRolesHandler>();
        services.AddScoped<Security.ReplaceUserRolesHandler>();
        services.AddScoped<Security.SetUserEmailHandler>();
        services.AddScoped<Security.ResetUserPasswordHandler>();
        services.AddScoped<Security.SetUserLockHandler>();
        services.AddScoped<Security.CorrectWindowsSidHandler>();
        services.AddScoped<Security.GetAccessDiagnosticsHandler>();
        services.AddScoped<Security.GetEffectiveAccessHandler>();
        services.AddScoped<DiffTemplateVersionsHandler>();

        // NAE plan N3: Air Limits Import permits.
        services.AddScoped<Permits.AirLimits.ProvisionAirLimitsHandler>();
        services.AddScoped<Permits.AirLimits.AirImportProfileHandler>();
        services.AddScoped<Permits.AirLimits.AirLimitsImportHandler>();
        services.AddScoped<Permits.AirLimits.GetAirLimitsPermitHandler>();
        services.AddScoped<Permits.AirLimits.GetAirScopeCodesHandler>();
        services.AddScoped<Permits.AirLimits.AirScopeColumns>();
        services.AddScoped<Permits.AirLimits.GetAirScopeFieldsHandler>();
        services.AddScoped<Permits.AirLimits.AirTypeSystemProvisioner>();

        // B167: один повтор ідемпотентного запису даних довідника, що програв одночасному однаковому запиту.
        services.AddScoped<Registries.RegistryWriteRetry>();

        // Paste/import of a permit table: saved column mapping, lookups by code or name, .xlsx sheet as text.
        services.AddScoped<Permits.Import.PermitImportMappingHandler>();
        services.AddScoped<Permits.Import.PermitImportLookupHandler>();
        services.AddScoped<Permits.Import.PermitImportWorkbookHandler>();
        services.AddScoped<PatchPresentationHandler>();
        services.AddScoped<ReplaceHeaderGroupsHandler>();

        // Зв'язки між таблицями версії (ФВ-2.12, ФВ-2.13)
        services.AddScoped<ListTableRelationsHandler>();
        services.AddScoped<SaveTableRelationHandler>();
        services.AddScoped<DeleteTableRelationHandler>();

        // Авторство структури шаблону: перший вертикальний зріз — аркуш
        // (ФВ-2.1..ФВ-2.5). Читання складу лишається на GetTemplateStructureHandler.
        services.AddScoped<SaveSheetDefHandler>();
        services.AddScoped<DeleteSheetDefHandler>();

        // D-474: розкладка версії (копія на місяць | рік із місяцями в колонках).
        services.AddScoped<SetTemplateLayoutHandler>();

        // ✎ B75: режим погодження версії (з поданням | без нього) і блокування рядків документа.
        services.AddScoped<SetTemplateWorkflowModeHandler>();
        services.AddScoped<Documents.RowLocks.GetRowLocksHandler>();
        services.AddScoped<Documents.RowLocks.CreateRowLocksHandler>();
        services.AddScoped<Documents.RowLocks.ReleaseRowLockHandler>();

        // ✎ B143 (D-538): прапорець картки «можна блокувати рядки» — те саме рішення, що й POST …/row-locks.
        services.AddScoped<Documents.RowLocks.RowLockCapability>();
        services.AddScoped<MonthInputAliasesHandler>();

        // Другий вертикальний зріз — таблиця на аркуші (W5.1), той самий патерн.
        services.AddScoped<SaveTableDefHandler>();
        services.AddScoped<DeleteTableDefHandler>();
        services.AddScoped<SaveTableRowExclusionHandler>(); // ✎ R3 F2: «Rows excluded when»

        // Третій і четвертий зрізи — колонка й рядок таблиці (ФВ-2.1..ФВ-2.5,
        // W5.2), за зразком аркуша й таблиці вище.
        services.AddScoped<SaveColumnDefHandler>();
        services.AddScoped<SaveColumnDefsBatchHandler>();
        services.AddScoped<GetColumnDefHandler>();
        services.AddScoped<DeleteColumnDefHandler>();
        services.AddScoped<SaveRowDefHandler>();
        services.AddScoped<DeleteRowDefHandler>();

        // Фундамент шапки документа: поля версії (той самий draft→publish
        // зріз, що колонка/рядок вище) і значення документа.
        services.AddScoped<Templates.GetHeaderFieldDefsHandler>();
        services.AddScoped<Templates.SaveHeaderFieldDefHandler>();
        services.AddScoped<Documents.GetDocumentHeaderHandler>();
        services.AddScoped<Documents.PatchDocumentHeaderHandler>();

        // Директива registry-lookup / cell-style, Частина B (PR B1): CRUD
        // стилю — той самий патерн, що колонка/рядок вище.
        services.AddScoped<SaveStyleDefHandler>();
        services.AddScoped<ListStyleDefsHandler>();
        services.AddScoped<SaveConditionalFormatsHandler>();
        services.AddScoped<GetConditionalFormatsHandler>();

        // П'ятий зріз — формула колонки чи рядка (W5.3), за зразком вище.
        services.AddScoped<SaveFormulaDefHandler>();
        services.AddScoped<FormulaManualOverrideHandler>(); // ✎ D-461
        services.AddScoped<DeleteFormulaDefHandler>();

        // Шостий і сьомий зрізи (W5.4): правила валідації таблиці
        // (ФВ-2.1..ФВ-2.5, продовжено на ValidationRule) і правила доступу до
        // періоду (ФВ-2.15). PeriodAccessRuleDef без природного коду — звідси
        // окремий Create (POST) на додачу до Save/Delete за id (докладніше в
        // PeriodAccessRuleHandlers.cs).
        services.AddScoped<SaveValidationRuleHandler>();
        services.AddScoped<DeleteValidationRuleHandler>();
        services.AddScoped<ListValidationRulesHandler>();
        services.AddScoped<CreatePeriodAccessRuleHandler>();
        services.AddScoped<SavePeriodAccessRuleHandler>();
        services.AddScoped<DeletePeriodAccessRuleHandler>();

        // Шаблони і проєкти: переліки і створення (модуль 1.7)
        services.AddScoped<Templates.ListTemplatesHandler>();
        services.AddScoped<Templates.CreateTemplateHandler>();
        services.AddScoped<Templates.ListTemplateVersionsHandler>();

        // Картка шаблону: читання з лічильником залежних, перейменування,
        // архівування (директива №15, BE-26).
        services.AddScoped<Templates.GetTemplateCardHandler>();
        services.AddScoped<Templates.RenameTemplateHandler>();
        services.AddScoped<Templates.SetTemplateArchivedHandler>();
        services.AddScoped<Templates.SetTemplateDocumentPolicyHandler>(); // B151
        services.AddScoped<Calculations.Sources.ListDocumentSourcesHandler>(); // P4
        services.AddScoped<Calculations.Sources.SwitchDocumentSourceStateHandler>(); // B80 N1 → P4
        services.AddScoped<Calculations.Sources.SwitchDocumentSourceFlagsHandler>(); // B179 L5 → P4
        services.AddScoped<DocumentDependencies.GetDependencyGraphHandler>(); // B179 L4

        services.AddScoped<Projects.ListProjectsHandler>();
        services.AddScoped<Projects.CreateProjectHandler>();
        services.AddScoped<Projects.ActivateProjectHandler>();
        services.AddScoped<Projects.ArchiveProjectHandler>();
        services.AddScoped<Projects.DeleteProjectHandler>();
        services.AddScoped<Projects.PurgeProjectHandler>(); // ✎ 25.11: видалення проєкту з даними (Project.DeleteWithData)
        services.AddScoped<Registries.Deletion.RegistryDeletionHandler>(); // ✎ 29.11: архів і видалення довідника (Registry.Delete)
        services.AddScoped<Documents.PurgeDocumentHandler>(); // ✎ 29.11: видалення документа з даними (Project.DeleteWithData)
        services.AddScoped<Projects.ChangeProjectTimeZoneHandler>();
        services.AddScoped<Projects.PreviewProjectWindowHandler>();       // project-window (етап 2)
        services.AddScoped<Projects.ChangeProjectWindowHandler>();
        services.AddScoped<Projects.SetProjectTemplateRuleHandler>();
        services.AddScoped<Projects.SetProjectOwnerHandler>();
        services.AddScoped<Projects.ProjectWindowSettingsHandlers>();
        services.AddScoped<Health.JobWindows.JobWindowHandlers>(); // integ-job-windows-screen
        services.AddScoped<Projects.Rollover.ProjectSuccessorFactory>();  // project-window (етап 5)
        services.AddScoped<Projects.Rollover.ProjectRolloverHandlers>();
        services.AddScoped<Projects.Rollover.ProjectRolloverSettingsHandlers>();
        services.AddScoped<Projects.Rollover.ProjectRolloverRunner>();
        services.AddScoped<Projects.Rollover.ProjectRolloverRecipientResolver>(); // project-window (етап 6): сповіщення
        services.AddScoped<Projects.Rollover.ProjectRolloverNotifier>();
        services.AddScoped<Projects.Rollover.ProjectRolloverRecipientHandlers>();
        services.AddScoped<Security.SearchUsersHandler>();
        services.AddScoped<Projects.Archive.ArchiveReadinessHandlers>();  // project-window (етап 7): готовність року, «не подається»
        services.AddScoped<Projects.Archive.ProjectAutoArchiveRunner>();
        services.AddScoped<Ports.IArchiveReadinessNotifier, Projects.Archive.ArchiveReadinessMailNotifier>(); // порція 2 (P2): листи
        services.AddScoped<Projects.Archive.ProjectArchiveSettingsHandlers>(); // етап 7, порція 2 (P1): перемикачі архіву
        services.AddScoped<Ports.IArchiveTransferNotifier, Projects.Archive.ArchiveReadinessMailNotifier>(); // P7a: листи перенесення
        services.AddScoped<Projects.Archive.ArchiveTransferPlanning>(); // P7a: план нічного перенесення
        services.AddScoped<Projects.Archive.ArchiveTransferPreviewHandler>();
        services.AddScoped<Projects.Archive.ArchiveTransferManualRunHandler>(); // лише тестові стенди (Testing:ArchiveTransferManualRun)
        services.AddScoped<Projects.Archive.ProjectUnarchiving>(); // P8a: повернення з архіву
        services.AddScoped<Projects.Archive.UnarchiveProjectHandler>();
        services.AddScoped<Projects.ChangeDocumentAccessModeHandler>(); // P-1129-ACCESS (порція 4)
        services.AddScoped<Projects.PreviewStreamEnforcementHandler>();  // project-window (етап 4): суворі правила потоків на проєкті
        services.AddScoped<Projects.ChangeStreamEnforcementHandler>();

        // Документи і комірки (модуль 1.8)
        services.AddScoped<CreateDocumentHandler>();
        services.AddScoped<GetDocumentTemplateHandler>();
        services.AddScoped<Projects.GetProjectTemplateTimelineHandler>();
        services.AddScoped<Projects.ListProjectTemplatesHandler>();   // B74 P3 (D-576)
        services.AddScoped<Projects.AttachProjectTemplateHandler>();
        services.AddScoped<Projects.DetachProjectTemplateHandler>();
        services.AddScoped<ListDocumentsHandler>();
        services.AddScoped<ListDocumentYearsHandler>();
        services.AddScoped<GetDocumentListSummaryHandler>();
        services.AddScoped<StepApproversResolver>();
        services.AddScoped<GetDocumentHandler>();
        services.AddScoped<Documents.CalcStatus.DocumentStaleMonths>();               // D-577 (L3)
        services.AddScoped<Documents.Issues.SheetMonthState>();                      // P-1204-ISSUES-ONE-SOURCE: одна функція свіжості
        services.AddScoped<Documents.SourceRefresh.RefreshFromSourceHandler>();
        services.AddScoped<Documents.CalcStatus.GetDocumentCalcStatusHandler>();      // D-577 (L3)
        services.AddScoped<Documents.Sources.GetDocumentSourceTemplatesHandler>();    // no-hardcode PR9d
        services.AddScoped<Ports.IRowExclusion, Calculations.RowExclusion.RowExclusionProvider>(); // R3 F1
        services.AddScoped<Documents.RequiredInputs.RequiredInputsScanner>();         // D-577 (L6)
        services.AddScoped<Documents.RequiredInputs.GetRequiredInputsHandler>();      // D-577 (L6)
        services.AddScoped<Documents.RequiredInputs.GetDocumentRequiredInputsHandler>(); // perf-missing-inputs-panel
        services.AddScoped<GetTableSliceHandler>();
        services.AddScoped<Documents.Paging.LogicalColumnReader>(); // doc-server-paging: a few columns as the slice shows them
        services.AddScoped<Documents.Paging.GetTableTotalsHandler>(); // doc-server-paging §4: totals row with watermark
        services.AddScoped<Documents.TableQuery.ManualCellsHandler>(); // manual values of a long table: filter, counter, steps
        services.AddScoped<Documents.TableQuery.TableQueryHandler>(); // doc-server-paging §2: server filter/sort, distinct
        services.AddScoped<CreateRowHandler>();
        services.AddScoped<DeleteRowHandler>();

        // Вирази, валідація і перерахунок (модулі 2.6–2.8)
        services.AddScoped<Validation.ValidationEngine>();
        services.AddScoped<Calculations.IRelationRecalculator, Calculations.RelationRecalculator>(); // D-230
        services.AddScoped<Recalculation.RecalculationService>();
        services.AddScoped<Recalculation.IRowLocalPreview, Recalculation.RowLocalPreview>(); // HSE401
        services.AddScoped<Recalculation.ColumnDefaultValues>(); // ✎ C-5: дефолти колонок у методологіях

        // ⚠ Той самий екземпляр у межах скоупу: подання мусить рахувати ТИМ
        // САМИМ `EcrDbContext`, у транзакції якого воно тримає блокування.
        services.AddScoped<Recalculation.ISubmitRecalculation>(
            sp => sp.GetRequiredService<Recalculation.RecalculationService>());
        services.AddScoped<ValidateDocumentHandler>();
        services.AddScoped<GetValidationResultHandler>();
        services.AddScoped<Templates.PublishTemplateVersionHandler>();
        services.AddScoped<Templates.TemplateOutputConnector>(); // fx-publish-connects-columns
        services.AddScoped<Templates.GetTemplateConnectionsHandler>();
        services.AddScoped<Templates.GetTableResultsHandler>(); // fx-column-shows-result
        services.AddScoped<Templates.SetColumnResultHandler>();

        // Безпека (модулі 3.1–3.3)
        services.AddScoped<Security.EnsureBootstrapAdminHandler>();
        services.AddScoped<Security.DisableBootstrapAdminHandler>();
        services.AddScoped<Security.ChangePasswordHandler>();
        services.AddScoped<Security.LoginHandler>();
        services.AddScoped<Security.GetCurrentUserHandler>();
        services.AddScoped<Security.StartSimulationHandler>();
        services.AddScoped<Security.EndSimulationHandler>();
        services.AddScoped<Security.GetSessionSettingsHandler>();
        services.AddScoped<Security.SaveSessionSettingsHandler>();

        // Безпека: ролі, користувачі, аудит (модулі 3.2, 3.9)
        services.AddScoped<Security.ListRolesHandler>();
        services.AddScoped<Security.ListPermissionsHandler>();
        services.AddScoped<Security.ListResourceGrantsHandler>();
        services.AddScoped<Security.ReplaceResourceGrantsHandler>();
        services.AddScoped<Security.PreviewRolePermissionsHandler>();
        services.AddScoped<Security.ReplaceRolePermissionsHandler>();
        services.AddScoped<Security.SetReceivesAlertsHandler>();
        services.AddScoped<Security.CreateRoleHandler>();
        services.AddScoped<Security.RenameRoleHandler>();
        services.AddScoped<Security.DeleteRoleHandler>();
        services.AddScoped<Security.ListGroupRoleAssignmentsHandler>();
        services.AddScoped<Security.AssignGroupRoleHandler>();
        services.AddScoped<Security.RevokeGroupRoleHandler>();
        services.AddScoped<Notifications.ListNotificationChannelsHandler>();
        services.AddScoped<Notifications.SaveNotificationChannelHandler>();
        services.AddScoped<Notifications.DeleteNotificationChannelHandler>();
        services.AddScoped<Notifications.ReplaceNotificationChannelSecretHandler>();
        services.AddScoped<Notifications.TestNotificationChannelHandler>();
        services.AddScoped<Notifications.GetSmtpSettingsHandler>();
        services.AddScoped<Notifications.SaveSmtpSettingsHandler>();
        services.AddScoped<Notifications.TestSmtpSettingsHandler>();
        services.TryAddSingleton<Ports.ISmtpEndpointPolicy, Notifications.SmtpEndpointPolicy>();
        services.AddScoped<Notifications.GetNotificationRulesHandler>();
        services.AddScoped<Notifications.ReplaceNotificationRulesHandler>();
        services.AddScoped<Notifications.ListNotificationDeliveriesHandler>();
        services.AddScoped<Security.CloneRoleHandler>();
        services.AddScoped<Security.ListUsersHandler>();
        services.AddScoped<Security.CreateUserHandler>();
        services.AddScoped<Audit.GetCellChangesHandler>();
        services.AddScoped<Audit.GetStructureChangesHandler>();
        services.AddScoped<Audit.GetSecurityEventsHandler>();
        services.AddScoped<Audit.ExportStructureChangesHandler>();
        services.AddScoped<Audit.GetWorkflowEventsHandler>();
        services.AddScoped<Audit.ExportCellChangesHandler>();
        services.AddScoped<Audit.ExportSecurityEventsHandler>();
        services.AddScoped<Audit.ExportWorkflowEventsHandler>();
        services.AddScoped<Consistency.GetConsistencyIssuesHandler>();
        services.AddScoped<Consistency.GetConsistencySummaryHandler>();
        services.AddScoped<Consistency.RunConsistencyCheckHandler>();
        services.AddScoped<Projects.CloneProjectHandler>();

        // Періоди (модуль 3.4)
        services.AddScoped<Periods.PeriodCalendarMaterializer>();
        services.AddScoped<Periods.BuildPeriodCalendarHandler>();
        services.AddScoped<Periods.SetCurrentPeriodHandler>();
        services.AddScoped<Periods.CurrentPeriodSettingHandlers>();
        services.AddScoped<Periods.ReopenPeriodHandler>();
        services.AddScoped<Periods.OpenDocumentPeriodReopenHandler>();
        services.AddScoped<Periods.GetDocumentPeriodReopenHandler>();
        services.AddScoped<Periods.ListProjectDocumentReopensHandler>();
        services.AddScoped<Periods.CloseDocumentPeriodReopenHandler>();

        // Feature (j): permit history «from date» of a row / header field.
        services.AddScoped<Permits.History.AddRowPermitHandler>();
        services.AddScoped<Permits.History.UndoRowPermitHandler>();
        services.AddScoped<Permits.History.AddHeaderPermitHandler>();
        services.AddScoped<Permits.History.UndoHeaderPermitHandler>();
        services.AddScoped<Calculations.ShownResults>();   // F200: the numbers of methodologies a history offers to divide
        services.AddScoped<Permits.History.GetPermitHistoryHandler>();
        services.AddScoped<Permits.History.ImportSplitCells>();
        services.AddScoped<Permits.History.SaveCellSplitsHandler>();
        services.AddScoped<Periods.GetPeriodCalendarHandler>();
        services.TryAddSingleton<Ports.IProjectWindowResolver>(Projects.ProjectWindowResolver.Instance); // project-window

        // Робочий процес (модулі 3.4–3.6)
        // ✎ P-1124-3 (D-609, людина 24.11): проведення стану аркушів у зрізи звітності прибрано разом
        // із конструктором зрізів — звітність лише SSRS над сирим шаром rpt.*.

        // ✎ D-451: листи «Аркуш подано/повернуто» (вимкнені, доки немає правила матриці) — після коміту дії.
        services.AddScoped<Workflow.SheetWorkflowNotifier>();
        services.AddScoped<Workflow.SubmitSheetHandler>();

        // ✎ D-442: блокування аркуша під затвердження й новий зріз після правки погоджувача.
        services.AddScoped<Workflow.ApprovalSnapshotRefresh>();
        services.AddScoped<Workflow.OutOfDateApproval>();
        services.AddScoped<Workflow.ApproveSheetHandler>();
        services.AddScoped<Workflow.ReopenDocumentHandler>();
        services.AddScoped<Workflow.RecalculateApprovedDependentsHandler>(); // B80 N5: явний перерахунок затверджених залежних (адміністратор)
        services.AddScoped<Workflow.GetSourceImpactHandler>(); // B80 N5: вплив затвердження/повернення джерела на залежні
        services.AddScoped<Documents.DeleteDocumentHandler>();
        services.AddScoped<Documents.DocumentSheetCopyHandler>();
        services.AddScoped<Documents.ChangeDocumentKeyHandler>();
        services.AddScoped<Documents.VersionMigration.MigrateDocumentVersionHandler>();
        services.AddScoped<Documents.VersionMigration.CellBindingCarry>(); // F342
        services.AddScoped<Workflow.GetWorkflowHistoryHandler>();
        services.AddScoped<Documents.VersionMigration.GetDocumentVersionMovesHandler>();
        services.AddScoped<Audit.SheetActivityQuery>();
        services.AddScoped<Audit.GetSheetActivityHandler>();
        services.AddScoped<Audit.SheetChangesSinceSubmission>();
        services.AddScoped<Audit.CellsChangedSinceSubmission>();
        services.AddScoped<Documents.ListDocumentVersionsHandler>();
        services.AddScoped<Documents.CompareDocumentVersionsHandler>();
        services.AddScoped<Workflow.RecallSheetHandler>();
        services.AddScoped<Workflow.GetSubmissionTargetHandler>(); // D-441 / AN-128: цільовий період подання
        services.AddScoped<Documents.GetApproverEditAvailabilityHandler>(); // борг D-445: правка поданого — погоджувач поточного кроку

        // EA-C: передача місяця третій стороні — керування й переходи станів.
        services.AddScoped<Documents.EditAssignments.ListEditAssignmentsHandler>();
        services.AddScoped<Documents.EditAssignments.UpsertEditAssignmentHandler>();
        services.AddScoped<Documents.EditAssignments.DeleteEditAssignmentHandler>();
        services.AddScoped<Documents.EditAssignments.ReassignEditAssignmentIssuerHandler>();
        services.AddScoped<Documents.EditAssignments.ListOrphanedEditAssignmentsHandler>();
        services.AddScoped<Documents.EditAssignments.ReassignOrphanedEditAssignmentsHandler>();
        services.AddScoped<Documents.EditAssignments.FillEditAssignmentHandler>();
        services.AddScoped<Documents.EditAssignments.RecallEditAssignmentHandler>();
        services.AddScoped<Documents.EditAssignments.ValidateEditAssignmentHandler>();
        services.AddScoped<Documents.EditAssignments.ReturnEditAssignmentHandler>();
        services.AddScoped<Documents.EditAssignments.ListEditAssignmentCandidatesHandler>();
        services.AddScoped<Documents.EditAssignments.ListMyEditAssignmentsHandler>();
        services.AddScoped<Workflow.ApprovalQueue.ListMyApprovalQueueHandler>();
        // ✎ D-449: «Повернуто на доопрацювання» у «My tasks».
        services.AddScoped<Workflow.ReturnedSheets.ListMyReturnedSheetsHandler>();
        services.AddScoped<Permits.MyTasks.ListMyPermitTasksHandler>(); // F295: "My tasks"
        services.AddScoped<Catalogue.SystemCatalogueHandler>(); // F400: what the system has
        services.AddScoped<Projects.MyTasks.ListMyProjectTasksHandler>(); // project-window (етап 6): «Мої завдання»
        services.AddScoped<Documents.EditAssignments.EditorSetsHandler>();
        services.AddScoped<Documents.EditAssignments.BatchEditAssignmentsHandler>();

        // D-443: передача власника документа (учасники документа).
        services.AddScoped<Documents.EditAssignments.TransferDocumentOwnerHandler>();

        // F384: a person who works some days in place of an owner.
        services.AddScoped<Documents.StandIns.OwnerStandInReader>();
        services.AddScoped<Documents.StandIns.OwnerStandInNotifier>();
        services.AddScoped<Documents.StandIns.OwnerStandInEnding>();
        services.AddScoped<Documents.StandIns.OwnerStandInCommands>();

        // Чат таблиці документа (TC): читання й запис; лише контракт у першому коміті лінії.
        services.AddScoped<Documents.Discussions.TableDiscussionQueries>();
        services.AddScoped<Documents.Discussions.TableDiscussionCommands>();

        // Живе оновлення сітки: маркер змін аркуша (опитування).
        services.AddScoped<Documents.SheetChanges.GetSheetChangesHandler>();

        // Локалізація (модуль 3.7)
        services.AddScoped<Localization.GetUiStringsHandler>();

        // Етап 4 — довідники та одиниці.
        services.AddSingleton<Registries.RegistryResolver>();
        services.AddScoped<Registries.ListRegistriesHandler>();
        services.AddScoped<Registries.GetDocumentLookupTargetsHandler>();
        services.AddScoped<Registries.CreateRegistryHandler>();
        services.AddScoped<Registries.GetRegistryEntriesHandler>();
        services.AddScoped<Registries.UpsertRegistryEntryHandler>();
        services.AddScoped<Registries.GetRegistryEntryHandler>();
        services.AddScoped<Registries.SetEntryValidityHandler>();
        services.AddScoped<Registries.Hierarchy.GetRegistryHierarchyHandler>();
        services.AddScoped<Registries.Hierarchy.SaveRegistryHierarchyHandler>();
        services.AddScoped<Registries.Hierarchy.GetRegistryTreeHandler>();
        services.AddScoped<Registries.Hierarchy.MoveRegistryEntryHandler>();
        services.AddScoped<Registries.Hierarchy.RetireRegistryEntryHandler>();
        services.AddScoped<Registries.Hierarchy.UnretireRegistryEntryHandler>();
        services.AddScoped<Registries.Hierarchy.PurgeRegistryEntryHandler>();
        services.AddScoped<Registries.Nae.ImportNaeFromAfHandler>();
        services.AddScoped<Registries.Nae.GetRegistryEntryReferencesHandler>();
        services.AddScoped<Registries.Nae.NaeTreeProvisioner>();
        services.AddScoped<Registries.Nae.NaeTreeNodePolicy>();
        services.AddScoped<Registries.Nae.NaeTreeManualHandler>();
        services.AddScoped<Registries.Nae.NaeTreeNodeApplier>();
        services.AddScoped<Registries.SwitchRegistrySourceHandler>();
        services.AddScoped<Registries.DeleteRegistryEntryHandler>();
        services.AddScoped<Preferences.ListUserPreferencesHandler>();
        services.AddScoped<Preferences.PutUserPreferenceHandler>();
        services.AddScoped<Preferences.DeleteUserPreferenceHandler>();
        services.AddScoped<Units.ConvertUnitHandler>();
        services.AddScoped<Units.CreateUnitHandler>();
        services.AddScoped<Units.UnitUsageHandler>();
        services.AddScoped<Templates.ColumnUsageHandler>();
        services.AddScoped<Units.DeleteUnitHandler>();
        services.AddScoped<Units.GetUnitHandler>();
        services.AddScoped<Units.UpdateUnitHandler>();

        // Крок 8 — конструктор довідника (`ФВ-8.12`): поля, зв'язки, правила,
        // мапінг і історія опису.
        services.AddScoped<Registries.GetRegistryDefinitionHandler>();
        services.AddScoped<Registries.GetRegistryTargetHandler>();
        services.AddScoped<Registries.GetSystemRegistryCodesHandler>(); // no-hardcode PR9
        services.AddScoped<Registries.SaveRegistryDefinitionHandler>();
        services.AddScoped<Registries.Retirement.RegistryFieldRetirementHandler>();
        services.AddScoped<Registries.Retirement.RegistryFieldReaders>();
        services.AddScoped<Registries.Retirement.GetRegistryValueReadersHandler>();
        services.AddScoped<Registries.Retirement.GetRetiredFieldReadsHandler>();
        services.AddScoped<Registries.GetRegistryDefinitionDraftHandler>();
        services.AddScoped<Registries.SaveRegistryDefinitionDraftHandler>();
        services.AddScoped<Registries.PublishRegistryDefinitionHandler>();
        services.AddScoped<Registries.DiscardRegistryDefinitionDraftHandler>();
        services.AddScoped<Registries.GetRegistryHistoryHandler>();
        services.AddScoped<Registries.GetRegistryUsageHandler>();
        services.AddScoped<Registries.GetRegistryEntryUsageHandler>(); // ФВ-8.14
        services.AddScoped<Registries.Impact.GetRegistryImpactHandler>(); // RT-25
        services.AddScoped<Registries.Impact.RecalculateImpactedHandler>(); // RT-25
        services.AddScoped<Registries.ImportRegistryEntriesHandler>();
        services.AddScoped<Registries.ListRegistryExternalKeysHandler>(); // FEATURE-REGISTRY-SYNC S2
        services.AddScoped<Registries.BindRegistryExternalKeyHandler>();
        services.AddScoped<Registries.UnbindRegistryExternalKeyHandler>();

        // ── FEATURE-REGISTRY-TABLES: append-only блоки треків (RT-01) ──
        // Крок дописує реєстрації ЛИШЕ під свій маркер; власники —
        // docs/build/FEATURE-REGISTRY-TABLES.md §9.0 і §9.1.
        // RT: keys
        services.AddScoped<Registries.Keys.RegistryKeyService>(); // RT-10a
        services.AddScoped<Registries.Keys.CheckRegistryKeyHandler>(); // RT-11

        // RT: data
        services.AddScoped<Registries.RegistryEntryWriter>(); // S6
        services.AddScoped<Registries.Rows.GetRegistryRowsHandler>(); // RT-13
        services.AddScoped<Registries.Rows.RegistryBatchHandler>(); // RT-14
        services.AddScoped<Registries.Rows.GetRegistryEntryHistoryHandler>(); // RT-15
        services.AddScoped<Registries.Export.ExportRegistryHandler>(); // RT-16
        services.AddScoped<Registries.Rules.RegistryRuleCompiler>(); // RT-17a
        services.AddScoped<Registries.Rules.IRegistryRuleEngine, Registries.Rules.RegistryRuleEngine>(); // RT-17a

        // PERMITS: types — типи дозволів над реєстрами (PM-03)
        services.AddScoped<Permits.ListPermitTypesHandler>();
        services.AddScoped<Permits.GetPermitTypeHandler>();
        services.AddScoped<Permits.GetPermitTypeUsageHandler>();
        services.AddScoped<Permits.CreatePermitTypeHandler>();
        services.AddScoped<Permits.ReplacePermitTypeHandler>();
        services.AddScoped<Permits.OpenPermitTypeVersionHandler>();
        services.AddScoped<Permits.DeletePermitTypeHandler>();
        services.AddScoped<Permits.PublishPermitTypeHandler>();

        // PERMITS: permits — екземпляри дозволів і життєвий цикл (PM-04)
        services.AddScoped<Permits.CreatePermitHandler>();
        services.AddScoped<Permits.GetPermitHandler>();
        services.AddScoped<Permits.GetPermitUsagesHandler>();
        services.AddScoped<Permits.ListPermitsHandler>();
        services.AddScoped<Permits.UpdatePermitHandler>();
        services.AddScoped<Permits.DeletePermitHandler>();
        services.AddScoped<Permits.ActivatePermitHandler>();
        services.AddScoped<Permits.EndPermitHandler>();
        services.AddScoped<Permits.RenewPermitHandler>();
        // PERMITS: bindings — прив'язки таблиць аркуша до дозволів (PM-09)
        services.AddScoped<Permits.Bindings.ListPermitBindingsHandler>();
        services.AddScoped<Permits.Bindings.GetPermitBindingHandler>();
        services.AddScoped<Permits.Bindings.SavePermitBindingHandler>();
        services.AddScoped<Permits.Bindings.DeletePermitBindingHandler>();
        // PERMITS: lists — списки вибору дозволів (PM-08e)
        services.AddScoped<Permits.Lists.ListPermitListsHandler>();
        services.AddScoped<Permits.Lists.GetPermitListHandler>();
        services.AddScoped<Permits.Lists.ChangePermitListItemsHandler>();
        services.AddScoped<Permits.Bindings.IPermitResolver, Permits.Bindings.PermitResolver>();
        services.AddScoped<Permits.Bindings.PreviewPermitBindingHandler>();
        services.AddScoped<Permits.Bindings.RefreshPermitBindingHandler>();
        // PERMITS: groups — групи типів дозволів як ціль Lookup (PRMG)
        services.AddSingleton<Permits.Groups.PermitGroupSnapshotCache>();
        services.AddScoped<Permits.Groups.PermitGroupResolver>();
        services.AddScoped<Permits.Groups.IPermitGroupResolver>(sp => sp.GetRequiredService<Permits.Groups.PermitGroupResolver>());
        services.AddScoped<Permits.Groups.ILookupTargetResolver>(sp => sp.GetRequiredService<Permits.Groups.PermitGroupResolver>());
        services.AddScoped<Permits.Groups.ListPermitGroupsHandler>();
        services.AddScoped<Permits.Groups.GetPermitGroupHandler>();
        services.AddScoped<Permits.Groups.CreatePermitGroupHandler>();
        services.AddScoped<Permits.Groups.UpdatePermitGroupHandler>();
        services.AddScoped<Permits.Groups.ReplacePermitGroupTypesHandler>();
        services.AddScoped<Permits.Groups.DeletePermitGroupHandler>();

        // RT: expressions

        // Редактор виразів (`ФВ-9.15a`): перевірка тексту і склад мови.
        services.AddScoped<Expressions.ValidateExpressionHandler>();
        services.AddScoped<Expressions.GetExpressionMetadataHandler>();
        services.AddScoped<Units.ListUnitsHandler>();
        services.AddScoped<Calculations.ListMethodologiesHandler>();
        services.AddScoped<Calculations.PublishMethodologyHandler>();
        services.AddScoped<Calculations.MethodologyPublishedIntentHandler>();
        services.AddScoped<Calculations.ChangedSettingsIntentHandler>();
        services.AddScoped<Templates.TemplateConnectedIntentHandler>();
        services.AddScoped<Calculations.IFormulaLinkRebuilder>(sp => sp.GetRequiredService<Calculations.PublishMethodologyHandler>());

        // PSS-23: ворота золотого набору для перемикання рушія — той самий scoped обробник публікації, явною реєстрацією.
        services.AddScoped<Calculations.IGoldenSetGate>(sp => sp.GetRequiredService<Calculations.PublishMethodologyHandler>());
        services.AddScoped<Calculations.SimulateMethodologyHandler>();
        services.AddScoped<Calculations.ListMethodologyVersionsHandler>();
        services.AddScoped<Calculations.ListMethodologyPublicationsHandler>();
        services.AddScoped<Calculations.CreateMethodologyVersionHandler>();
        services.AddScoped<Calculations.ListMethodologyFormulasHandler>();

        // B-07: версія з маршруту мусить належати методології з маршруту.
        services.AddScoped<Calculations.MethodologyVersionScope>();

        // MS: скрипт методології (авторство, перевірки, матеріалізація, перегляд). Рушій виконання й
        // `IScriptPreviewRunner` реєструє проєкт розрахунків.
        services.AddScoped<Calculations.Scripting.ScriptSourceCompiler>();
        services.AddScoped<Calculations.Scripting.ScriptEnvironmentChecker>();
        services.AddScoped<Calculations.Scripting.ScriptMaterializer>();
        services.AddScoped<Calculations.Scripting.ScriptDerivedRulesBackfill>();
        services.AddScoped<Calculations.RegistryReads.PublishedRegistryUseReader>();
        services.AddScoped<Calculations.Scripting.ScriptPublishChecks>();
        services.AddScoped<Calculations.Scripting.ScriptAnalyzer>();
        services.AddScoped<Calculations.Scripting.GetMethodologyScriptHandler>();
        services.AddScoped<Calculations.Scripting.SaveMethodologyScriptHandler>();
        services.AddScoped<Calculations.Scripting.ValidateMethodologyScriptHandler>();
        services.AddScoped<Calculations.Scripting.FormatScriptConstHandler>();
        services.AddScoped<Calculations.Scripting.PreviewMethodologyScriptHandler>();
        services.AddScoped<Calculations.Scripting.ParityMethodologyScriptHandler>();
        services.AddScoped<Calculations.Scripting.GetScriptTablesHandler>();
        services.AddScoped<Calculations.Scripting.Migration.ApplyScriptPackageHandler>();
        services.AddScoped<Calculations.Scripting.Migration.SwitchScriptEngineHandler>();
        services.AddScoped<Calculations.Scripting.Migration.FinalizeFormulasHandler>();

        // Авторство методології з нуля (директива №09, `W6`): сама методологія,
        // константи, правила відбору, виходи, золотий набір, режими і прив'язка
        // до колонки документа.
        services.AddScoped<Calculations.CreateMethodologyHandler>();
        services.AddScoped<Calculations.Package.ExportMethodologyPackageHandler>(); // пакет скриптових методологій v2
        services.AddScoped<Calculations.Package.ImportMethodologyScriptPackageHandler>();
        services.AddScoped<Calculations.ListMethodologyRulesHandler>();
        services.AddScoped<Calculations.SaveMethodologyRuleHandler>();
        services.AddScoped<Calculations.ListMethodologySubstancesHandler>();
        services.AddScoped<Calculations.SaveMethodologySubstancesHandler>();
        services.AddScoped<Calculations.ListMethodologyRequiredInputsHandler>();
        services.AddScoped<Calculations.ListDerivedRequiredInputsHandler>(); // D-578
        services.AddScoped<Calculations.SaveMethodologyRequiredInputHandler>();
        services.AddScoped<Calculations.DeleteMethodologyRequiredInputHandler>();
        services.AddScoped<Calculations.ListMethodologyTestCasesHandler>();
        services.AddScoped<Calculations.SaveMethodologyTestCaseHandler>();
        services.AddScoped<Calculations.SetMethodologyModesHandler>();
        services.AddScoped<Calculations.SetMethodologyRowActivityFilterHandler>();
        services.AddScoped<Calculations.GetMethodologyTraceStepsHandler>();
        services.AddScoped<Calculations.SetMethodologyTraceStepsHandler>();
        services.AddScoped<Calculations.RenameMethodologyHandler>();
        services.AddScoped<Calculations.ListCalculationBindingsHandler>();
        services.AddScoped<Calculations.GetBindingSummaryHandler>();
        services.AddScoped<Calculations.GetBindingPageHandler>();
        services.AddScoped<Calculations.SaveCalculationBindingHandler>();
        services.AddScoped<Calculations.DeleteMethodologyVersionHandler>();
        services.AddScoped<Templates.DiscardTemplateVersionHandler>();
        services.AddScoped<Calculations.MethodologyCoverageHandler>();
        services.AddScoped<Calculations.RuleCoverageHandler>();
        services.AddScoped<Calculations.CompareMethodologyVersionsHandler>();
        services.AddScoped<Documents.GetCalculationResultsHandler>();
        services.AddScoped<Documents.CalculationYear.CalculationYearViewBuilder>();
        services.AddScoped<Documents.CalculationYear.GetCalculationYearHandler>();
        services.AddScoped<Documents.CalculationYear.ExportCalculationYearHandler>();
        services.AddScoped<Documents.GetCalculationRunStatusHandler>();
        services.AddScoped<Documents.GetCalculationIssuesHandler>();
        services.AddScoped<Documents.Waiting.WaitingIssues>();
        services.AddScoped<Documents.Waiting.LeaveAsApprovedHandler>();
        services.AddScoped<Documents.Waiting.GetWaitingValuesHandler>();
        services.AddScoped<Documents.GetCalculationStepsHandler>();
        services.AddScoped<Documents.RowStatusVisibility>(); // ✎ R3 F2: narrowed readers of row statuses
        services.AddScoped<Documents.GetRowCalculationStatusHandler>(); // ✎ R3 F2 (AC-8)
        services.AddScoped<Calculations.RunCalculationHandler>();
        services.AddScoped<Localization.SetUiStringHandler>();
        services.AddScoped<Localization.GetUiStringCoverageHandler>();
        services.AddScoped<Localization.ListUiStringsHandler>();
        services.AddScoped<Localization.ExportUiStringsCsvHandler>();
        services.AddScoped<Localization.UiStringImportHandler>();

        // ⚠ PatchCellsHandler і RecalculateDocumentHandler зареєстровані з
        // Етапу 3. Раніше їх не було через IBackgroundJobScheduler без
        // реалізації (`Q-051`), і це виявилося гіршим за відсутність черги:
        // без реєстрації DocumentsController не створювався взагалі, і 500
        // отримували ВСІ його ендпоінти. Тепер планувальник зареєстрований як
        // явна відмова ECR-SYS-0503 (QuartzJobScheduler без фабрики), а справжня
        // черга приходить на Етапі 5 разом із рішенням щодо LGPL (D-09).
        services.AddScoped<Documents.PatchCellsHandler>();
        services.AddScoped<Documents.PatchCellStylesHandler>();
        services.AddScoped<Documents.RecalculateDocumentHandler>();

        // Етап 5: обмін із Excel, звітність, інтеграція, стан задач.
        services.AddScoped<Documents.GetDocumentTablesHandler>();
        services.AddScoped<Documents.Opening.GetDocumentOpeningHandler>();
        services.AddScoped<Documents.GetTableStatusHandler>();
        services.AddScoped<Documents.ExportDocumentHandler>();
        services.AddScoped<Documents.DownloadExportHandler>();
        services.AddScoped<Documents.ExportMarksReader>();
        services.AddScoped<Documents.DocumentDataExporter>();
        services.AddScoped<Documents.PreviewImportHandler>();
        services.AddScoped<Documents.ApplyImportHandler>();
        services.AddScoped<Reporting.GetCampaignDocumentsHandler>(); // ✎ campaign-attention (B1/B2/B4)
        services.AddScoped<Integration.ListSourceEntitiesHandler>();
        services.AddScoped<Integration.CollectFromSourceHandler>();
        services.AddScoped<Calculations.Subjects.CalcSubjectService>(); // ✎ integ-calc-subject: розрахунки без документа
        services.AddScoped<Calculations.Subjects.ReopenCalcSubjectPeriodHandler>(); // project-window (етап 4, §7.6)
        services.AddScoped<Calculations.Subjects.RunCalcSubjectHandler>();
        services.AddScoped<Calculations.Subjects.CalcSubjectSync.CalcSubjectSyncHandler>(); // ✎ integ-calc-pi-1
        services.AddScoped<Calculations.Subjects.CalcSubjectSync.CalcSubjectStreamService>();
        services.AddScoped<Calculations.Subjects.CalcSubjectViewRefresh>(); // ✎ calc-pi-2b: rpt.cs_<Code>
        services.AddScoped<Calculations.Subjects.CalcSubjectCompositionSweep>(); // ✎ integ-flert-ui (AC-4)
        services.AddScoped<Calculations.Subjects.ExportCalcSubjectResultsHandler>(); // ✎ integ-flert-ui: вивантаження «Flaring»
        services.AddScoped<GasComposition.GasCompositionService>(); // D-610: сторінка «Склад газу» (власник — ECR)
        services.AddScoped<Registries.LockedMonthsAtCommit>();
        services.AddScoped<Registries.FlaringRegistryLock>(); // DESIGN-sg-flaring §5.7 (C4): замкнені місяці довідників факелів
        services.AddScoped<Localization.ReadableNames>();
        services.AddScoped<Integration.GetJobStatusHandler>();
        services.AddScoped<Integration.ListJobsHandler>();
        services.AddScoped<Integration.GetJobsSummaryHandler>();
        services.AddScoped<Integration.CountJobsHandler>();
        services.AddScoped<Integration.GetJobStatisticsHandler>();
        services.AddScoped<Integration.RestartJobHandler>();
        services.AddScoped<Integration.CancelJobHandler>();
        services.AddScoped<Integration.CollectionScheduleApplier>();

        // BE-21b: розклад збору редагується з інтерфейсу (ФВ-14.3).
        services.AddScoped<Integration.ListCollectionSchedulesHandler>();
        services.AddScoped<Integration.CreateCollectionScheduleHandler>();
        services.AddScoped<Integration.SaveCollectionScheduleHandler>();
        services.AddScoped<Integration.DeleteCollectionScheduleHandler>();

        // BE-21: конфігурація самих джерел і перевірка з'єднання (ФВ-14.3).
        // ⚠ Ворота проби — СИНГЛТОН: вони стережуть паралельні запити до одного
        // джерела, а scoped-екземпляр жив би рівно один запит і не стеріг би нічого.
        services.AddSingleton<Integration.SourceProbeGate>();
        services.AddScoped<Integration.ListDataSourcesHandler>();
        services.AddScoped<Integration.SaveDataSourceHandler>();
        services.AddScoped<Integration.TestDataSourceConnectionHandler>();
        services.AddSingleton<Integration.SourceTargetLockout>();
        services.AddScoped<Integration.TestDataSourceFormHandler>();
        services.AddScoped<Integration.BrowseSourceCatalogHandler>();
        services.AddSingleton(Integration.SourceReadGate.Shared); // ✎ SRC-6: одна стеля читань майстра й перегляду потоку
        services.AddScoped<Integration.SourceObjectCatalogHandler>(); // integ-pi-source-wizard: колонки вʼюх RTQP і перегляд

        // ФВ-13.17: «Перевірити конфігурацію» до першого збору — пробне
        // читання одного значення тим самим адаптером, що збір.
        services.AddScoped<Integration.ProbeSourcePathHandler>();

        // Журнал прогонів збору (ФВ-5.23).
        services.AddScoped<Integration.ListCollectionRunsHandler>();
        services.AddScoped<Integration.GetCollectionRunHandler>();
        services.AddScoped<Integration.ListCoverageEventsHandler>();

        // Перегляд мапінгу на реальних рядках джерела (`ФВ-13.14`).
        services.AddScoped<Sources.PreviewMappingHandler>();

        // D-463: «Дані з PI» (адміністратор інтеграції) і «Звідки це значення» (комірка документа).
        services.AddScoped<Integration.RawData.RawDataHandler>();
        services.AddScoped<Integration.RawData.CellSourceHandler>();
        services.AddScoped<Integration.RawData.PiEventDataHandler>();

        // Заведення мапінгу поля джерела (Прогалина 1 директиви паритету).
        services.AddScoped<Sources.CreateEntityFieldMapHandler>();

        // ФВ-13.11: сутність збору заводиться з вебу; прив'язка до довідника (ФВ-8.11).
        services.AddScoped<Sources.CreateSourceEntityHandler>();
        services.AddScoped<Sources.ReclassifySourceEntitiesHandler>(); // AC-R: перенесення наявних на види D-597.
        services.AddScoped<Sources.BindSourceEntityRegistryHandler>();
        services.AddScoped<Sources.SetSourceEntityRegistryPolicyHandler>(); // D-212: політика синку довідника
        services.AddScoped<Sources.SetSourceEntityKeyAttributeHandler>(); // PI-FLOW-C2: атрибут бізнес-ключа
        services.AddScoped<Sources.ResolveSourceElementIdsHandler>(); // all1217-pi-data-flow: ID елементів AF
        services.AddScoped<Sources.SetSourceEntityActiveHandler>(); // fx-source-entity-active-toggle
        services.AddScoped<Sources.Deletion.SourceDeleteHandler>(); // ✎ integ-source-delete-cascade: кошик з'єднань/сутностей/потоків
        services.AddScoped<Sources.Deletion.SourceDeletionPurgeHandler>();
        services.AddScoped<Sources.Deletion.ISourceDeletionScheduling, Sources.Deletion.SourceDeletionScheduling>();
        services.AddScoped<Sources.SetSourceEntityColumnsHandler>(); // integ-pi-source-wizard lane 2: колонки з ролями
        services.AddScoped<Sources.SourceDryRunHandler>(); // integ-pi-source-wizard lane 4: пробне читання по місяцях
        services.AddScoped<Sources.SourceStreamFromRolesHandler>(); // integ-pi-source-wizard lane 5: потік з ролей

        // BE-27: дії над наявним мапінгом — пауза/відновлення, приймання зміни
        // одиниці джерела (ФВ-16.9), видалення з перевіркою наслідків.
        services.AddScoped<Sources.SetEntityFieldMapPausedHandler>();
        services.AddScoped<Sources.AcceptSourceUnitChangeHandler>();
        services.AddScoped<Sources.DeleteEntityFieldMapHandler>();

        // HSE301 A6: API подій джерела — каталог шаблонів, проба, мапінг, таблиця подій, «Отримати з PI зараз».
        services.AddScoped<Integration.SourceEvents.ListEventTemplatesHandler>();
        services.AddScoped<Integration.SourceEvents.ProbeSourceEventsHandler>();
        services.AddScoped<Integration.SourceEvents.ListSourceEventsHandler>();
        services.AddScoped<Integration.SourceEvents.SyncSourceEventsHandler>();
        services.AddScoped<Sources.ListSourceEventMapsHandler>();
        services.AddScoped<Sources.CreateSourceEventMapHandler>();
        services.AddScoped<Sources.UpdateSourceEventMapHandler>();
        services.AddScoped<Sources.DeleteSourceEventMapHandler>();

        // HSE301 A1: CRUD прив'язок вікна рядка (ext.RowWindowMap).
        services.AddScoped<Sources.ListRowWindowMapsHandler>();
        services.AddScoped<Sources.CreateRowWindowMapHandler>();
        services.AddScoped<Sources.UpdateRowWindowMapHandler>();
        services.AddScoped<Sources.DeleteRowWindowMapHandler>();

        // D-603: прив'язки комірки місячної колонки до PI (ext.CellSourceBinding).
        services.AddScoped<Sources.CellBindings.ListCellBindingsHandler>();
        services.AddScoped<Sources.CellBindings.CellBindingSupportHandler>();
        services.AddScoped<Sources.CellBindings.CreateCellBindingsHandler>();
        services.AddScoped<Sources.CellBindings.UpdateCellBindingHandler>();
        services.AddScoped<Sources.CellBindings.DeactivateCellBindingHandler>();
        services.AddScoped<Sources.CellBindings.ConvertLegacyMapsHandler>(); // D-603 крок 10

        // BE-07: публічні дані екрана входу. Єдиний обробник, який НЕ перевіряє
        // жодного права — бо викликається до автентифікації; склад полів і
        // причина кожного з них — у самому файлі.
        services.AddScoped<PublicApi.GetPublicBootstrapHandler>();

        // BE-18: факти про процес і текст команди для DBA на `/admin/health`.
        services.AddScoped<Health.GetSystemFactsHandler>();
        services.AddScoped<Health.GetPartitionScriptHandler>();

        // BE-19: пошук даних для командної палітри.
        services.AddScoped<Search.SearchHandler>();

        // Доменні служби без стану
        services.AddSingleton<ChangeClassifier>();

        return services;
    }
}
