using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.Infrastructure.Startup;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Quartz;

namespace Ecr.Infrastructure;

/// <summary>Реєстрація інфраструктури в контейнері.</summary>
public static class DependencyInjection
{
    /// <summary>Ім'я рядка підключення. Значення задається змінною <c>ECR_ConnectionStrings__Ecr</c>.</summary>
    /// <summary>Name of the connection string.</summary>
    public const string ConnectionName = "Ecr";

    /// <summary><c>Application Name</c> процесу Api (PSS-03).</summary>
    public const string ApiApplicationName = "Ecr.Api";

    /// <summary><c>Application Name</c> дочірнього процесу воркера перерахунку (PSS-03).</summary>
    public const string WorkerChildApplicationName = "Ecr.Worker.Child";

    /// <summary>Додає EF Core, сховища, кеш і безпеку.</summary>
    /// <remarks>
    /// ⚠ Тут реєструється лише те, чиї реалізації **існують**. Порти етапу 5
    /// (<c>ICollectionStore</c>,
    /// <c>IJobProgress</c>)
    /// не реєструються, бо реалізацій ще немає. Зареєструвати їх «на майбутнє»
    /// не можна: у Development контейнер перевіряється при побудові, і
    /// застосунок просто не стартував би.
    /// </remarks>
    /// <param name="services">Колекція сервісів хоста.</param>
    /// <param name="configuration">Конфігурація хоста.</param>
    /// <param name="applicationName">
    /// PSS-03: <c>Application Name</c> з'єднань процесу (<c>sys.dm_exec_sessions.program_name</c>) — за ним DBA
    /// відрізняє навантаження Api від воркера, а необов'язковий Resource Governor (<c>Sql/16-resource-governor.sql</c>)
    /// класифікує сеанси. Api — <see cref="ApiApplicationName"/>; воркер передає <see cref="WorkerChildApplicationName"/>.
    /// </param>
    public static IServiceCollection AddEcrInfrastructure(
        this IServiceCollection services, IConfiguration configuration, string applicationName = ApiApplicationName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var connectionString = configuration.GetConnectionString(ConnectionName);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            // ⚠ Саме IsNullOrWhiteSpace, а не перевірка на null: у
            // appsettings.json ключ присутній із ПОРОЖНІМ значенням (Q-029) —
            // щоб було видно, що він існує, і щоб секрет не потрапив у файл.
            // Перевірка лише на null пропустила б порожній рядок далі, і
            // падало б аж у SqlConnection із «ConnectionString property has
            // not been initialized» — без натяку, де саме шукати.
            throw new InvalidOperationException(
                "The connection string 'Ecr' is not set. It is read from the environment variable " +
                "ECR_ConnectionStrings__Ecr and is NOT kept in appsettings.json (D-11).");
        }

        // ⛔ AN-106 (P1-01, аудит 2026-10-09b): `Max Pool Size` ніде не задавався — діяв дефолт
        // SqlClient 100. 100 редакторів, чиї PATCH чекають блокування переносу версії, вичерпували
        // пул, і решта запитів (відкриття документа, вхід) падала на `Connect Timeout`. Явний дефолт
        // `Database:MaxPoolSize`; значення в самому рядку підключення (адміністратор) має перевагу.
        // ⚠ Тут, ДО `UseSqlServer`: решта читачів бере рядок через `Database.GetConnectionString()`,
        // тож пул один (пули SqlClient ключуються ТОЧНИМ рядком підключення).
        connectionString = WithDefaultMaxPoolSize(
            connectionString, Math.Max(1, ReadInt(configuration, "Database:MaxPoolSize", 200)));

        // PSS-03: ім'я застосунку в з'єднанні — до `UseSqlServer`, з тієї ж причини (один рядок = один пул).
        connectionString = WithDefaultApplicationName(connectionString, applicationName);

        // L1-01: збережений новий штамп скидає його кеш (`SecurityStampCacheInvalidator`).
        services.AddSingleton<SecurityStampCacheInvalidator>();

        // Епоха кешу лічильників "результати застаріли": піднімається після коміту запису комірок і перемикання
        // актуального прогону (`StaleCountsEpoch`); входить у ключ кешу `DocumentListSummaryStore`.
        services.AddSingleton<StaleCountsEpoch>();
        // B125: сигнал черги — перехоплювач транзакцій: постановка в транзакції будить воркер лише після коміту.
        services.AddSingleton<Jobs.JobQueueSignal>();
        // Стеля DOP запитів карти застарілості (`-- StaleMap:*`): малий мінімальний грант пам'яті, без черги RESOURCE_SEMAPHORE.
        services.AddSingleton(_ => new StaleMapQueryHintInterceptor(
            ReadInt(configuration, StaleMapQueryHintInterceptor.MaxDopKey, StaleMapQueryHintInterceptor.DefaultMaxDop)));
        // PR4 (W1): MAXDOP hint for the reads of a recalculation execution (Jobs:Recalculation:QueryMaxDop).
        services.AddSingleton(_ => new RecalcQueryHintInterceptor(
            ReadInt(configuration, RecalcQueryHintInterceptor.MaxDopKey, RecalcQueryHintInterceptor.DefaultMaxDop)));
        services.AddDbContext<EcrDbContext>((sp, options) =>
            options.AddInterceptors(
                sp.GetRequiredService<RecalcQueryHintInterceptor>(),
                sp.GetRequiredService<SecurityStampCacheInvalidator>(),
                sp.GetRequiredService<StaleCountsEpoch>(),
                sp.GetRequiredService<Jobs.JobQueueSignal>(),
                sp.GetRequiredService<StaleMapQueryHintInterceptor>()).ConfigureEfFailureLogLevels().UseSqlServer(connectionString, sql =>
            {
                sql.MigrationsHistoryTable("__EFMigrationsHistory", "dbo");
                // ⛔ Саме `Database:`, а не `Sql:` (`S-11`). Префікс у файлі
                // перейменували, а обидва читачі лишили на старому — і
                // налаштування мовчки перестали діяти. Тут дефолт випадково
                // дорівнював значенню у файлі, тож дефект не проявлявся б до
                // першої зміни таймаута адміністратором.
                sql.CommandTimeout(ReadInt(configuration, "Database:CommandTimeoutSeconds", 60));

                // Повтори на транзієнтних збоях. ⚠ Транзакцію з таким
                // налаштуванням треба виконувати цілком усередині
                // ExecutionStrategy — інакше повтор розірве її посередині.
                // PSS-12: у Api тайм-аут команди (-2) і 8645 НЕ повторюються (`ApiSqlRetryingExecutionStrategy`);
                // воркер лишає стандартну стратегію.
                if (string.Equals(applicationName, ApiApplicationName, StringComparison.Ordinal))
                {
                    sql.ExecutionStrategy(deps => new ApiSqlRetryingExecutionStrategy(
                        deps, maxRetryCount: 3, maxRetryDelay: TimeSpan.FromSeconds(5)));
                }
                else
                {
                    sql.EnableRetryOnFailure(
                        maxRetryCount: 3,
                        maxRetryDelay: TimeSpan.FromSeconds(5),
                        errorNumbersToAdd: [SqlStallClassifier.JobTargetNotLockedNumber]);
                }
            }));

        // First of all: whatever starts after it stamps by the clock of the database (DatabaseClock, registered below).
        services.AddHostedService<DatabaseClockRefresher>();

        // F-13. Читач архіву, від якого залежать і NormalizedCellStore, і
        // RowStore (фолбек «гаряча схема порожня → перевір arc.*»); Scoped,
        // бо тримає EcrDbContext, а той теж Scoped.
        services.AddScoped<ArchiveAwareCellReader>();
        // Q-17: декоратор маршрутизації місячних стовпців; прапор `Collection:MonthColumnRouting` (за замовчуванням
        // вимкнено) читає роутер — вимкнено, декоратор лише передає виклики в NormalizedCellStore.
        services.AddScoped<NormalizedCellStore>();
        // ⚠ Конфігурація — із замикання, а не з DI: граф задачі в Ecr.Worker.Tests збирається без `IConfiguration`.
        // D-474: розкладка версії шаблону — реєстр у пам'яті процесу; оновлювач стартує з хостом (у Worker його
        // повертає ChildComposition, бо та прибирає фонові служби складання Api).
        services.AddSingleton<ITemplateLayoutRegistry, TemplateLayoutRegistry>();
        services.AddHostedService<TemplateLayoutRegistryRefresher>();
        services.AddScoped<IMonthColumnRouter>(sp => new MonthColumnRouter(
            sp.GetRequiredService<EcrDbContext>(), configuration, sp.GetRequiredService<ITemplateLayoutRegistry>()));
        // PR3 review (memory): ceiling of a year owner prefetch (Jobs:Recalculation:OwnerPrefetchMaxCells).
        var ownerPrefetchMaxCells = ReadInt(
            configuration, MonthRoutedCellStore.OwnerPrefetchMaxCellsKey, MonthRoutedCellStore.DefaultOwnerPrefetchMaxCells);
        services.AddScoped<ICellStore>(sp => new MonthRoutedCellStore(
            sp.GetRequiredService<NormalizedCellStore>(),
            sp.GetRequiredService<IMonthColumnRouter>(),
            sp.GetRequiredService<IMetadataCache>(),
            sp.GetRequiredService<EcrDbContext>())
        {
            OwnerPrefetchMaxCells = ownerPrefetchMaxCells,
            PageCells = new PageCellReader(sp.GetRequiredService<EcrDbContext>(), sp.GetRequiredService<ArchiveAwareCellReader>()),
        });
        services.AddScoped<ICellStyleStore, CellStyleStore>();

        // doc-server-paging §8: projected cells of a server query; the owner overlay is the slice's own (MonthRoutedCellStore).
        services.AddScoped<ITableQueryCellReader>(sp => new TableQueryCellReader(
            sp.GetRequiredService<EcrDbContext>(),
            sp.GetRequiredService<ArchiveAwareCellReader>(),
            new MonthRoutedCellStore(
                sp.GetRequiredService<NormalizedCellStore>(),
                sp.GetRequiredService<IMonthColumnRouter>(),
                sp.GetRequiredService<IMetadataCache>(),
                sp.GetRequiredService<EcrDbContext>())));
        services.AddScoped<IFormulaOverrideStore, FormulaOverrideStore>(); // ✎ D-461: ручне значення замість формули
        services.AddScoped<ICellSourceCatalog, CellSourceCatalog>(); // ✎ D-603: прив'язки комірок до PI і значення PI
        services.AddScoped<IRowStore, RowStore>();
        services.AddScoped<ITableRowStateReader, TableRowStateReader>(); // doc-server-paging: page row state by id
        services.AddScoped<ITableTotalsReader, TableTotalsReader>(); // doc-server-paging §4: version mark and SQL sums
        services.AddScoped<IDocumentHeaderStore, DocumentHeaderStore>();
        services.AddScoped<ITableFillStore, TableFillStore>();
        services.AddScoped<IDocumentListSummaryStore, DocumentListSummaryStore>();
        services.AddScoped<ICampaignSummaryStore, CampaignSummaryStore>();
        services.AddScoped<IProjectRecalculationFailures, Jobs.ProjectRecalculationFailures>();
        services.AddScoped<ICampaignDocumentStore, CampaignDocumentStore>(); // ✎ campaign-attention (B1/B2)
        services.AddSingleton(new Application.Reporting.CampaignProgressPolicy(Math.Max(0,
            ReadInt(configuration, "Campaign:AtRiskDays", Application.Reporting.CampaignProgressPolicy.DefaultAtRiskDays))));

        // Каталог джерела читають перед екраном: межа коротка, 1–60 с (ФВ-13.13).
        services.AddSingleton(new Application.Integration.SourceCatalogPolicy(TimeSpan.FromSeconds(Math.Clamp(
            ReadInt(configuration, Application.Integration.SourceCatalogPolicy.TimeoutSecondsKey, Application.Integration.SourceCatalogPolicy.DefaultTimeoutSeconds),
            1, Application.Integration.SourceCatalogPolicy.MaxTimeoutSeconds))));
        // no-hardcode-sources AC-1: імена колонок для підказок ролей майстра — з конфігурації, типово стандарт RTQP.
        services.AddSingleton(Application.Integration.SourceColumnHints.From(key => configuration[key]));
        services.AddSingleton(Domain.Services.MonthColumnCodes.From(configuration[Domain.Services.MonthColumnCodes.Key]));
        // source-test-hang: дедлайн перевірки з'єднання поверх драйвера, 1–90 с (стеля — клієнт чекає 90 + 15 с).
        services.AddSingleton(new Application.Integration.SourceTestPolicy(TimeSpan.FromSeconds(Math.Clamp(
            ReadInt(configuration, Application.Integration.SourceTestPolicy.TimeoutSecondsKey, Application.Integration.SourceTestPolicy.DefaultTimeoutSeconds),
            1, Application.Integration.SourceTestPolicy.MaxTimeoutSeconds))));
        // ✎ integ-source-delete-cascade: строк кошика (днів, 0 — стерти при найближчому проході) і порція стирання.
        services.AddSingleton(new Application.Sources.Deletion.SourceDeletionPolicy(
            Math.Clamp(ReadInt(configuration, Application.Sources.Deletion.SourceDeletionPolicy.RetentionDaysKey, Application.Sources.Deletion.SourceDeletionPolicy.DefaultRetentionDays), 0, 3650),
            Math.Clamp(ReadInt(configuration, Application.Sources.Deletion.SourceDeletionPolicy.BatchSizeKey, Application.Sources.Deletion.SourceDeletionPolicy.DefaultBatchSize), 100, 100_000)));
        services.AddScoped<Application.Sources.Deletion.ISourceDeletionStore, Persistence.Deletion.SourceDeletionStore>();
        services.AddScoped<Application.Sources.Deletion.ISourceDeleteImpactProvider, Persistence.Deletion.ScopeImpactProvider>();
        services.AddScoped<Application.Sources.Deletion.ISourceDeleteImpactProvider, Persistence.Deletion.RowCountImpactProvider>();
        services.AddScoped<Application.Sources.Deletion.ISourceDeleteImpactProvider, Persistence.Deletion.StreamImpactProvider>();
        services.AddScoped<Application.Sources.Deletion.ISourceDeleteImpactProvider, Persistence.Deletion.DocumentImpactProvider>();
        services.AddScoped<Application.Sources.Deletion.ISourceDeleteImpactProvider, Persistence.Deletion.ArchiveImpactProvider>();
        services.AddScoped<Application.Sources.Deletion.ISourceDeleteImpactProvider, Persistence.Deletion.StreamValueImpactProvider>();
        services.AddScoped<Application.Sources.Deletion.ISourceDeleteImpactProvider, Persistence.Deletion.ConfigurationImpactProvider>();
        services.AddScoped<Application.Sources.Deletion.ISourceDeleteImpactProvider, Persistence.Deletion.RunningImpactProvider>();
        services.AddScoped<ITemplateVersionStore, TemplateVersionStore>();
        services.AddScoped<TemplatePackageReader>(); // пакет шаблону (експорт і стан для імпорту)
        services.AddScoped<ITemplatePackageReader>(sp => sp.GetRequiredService<TemplatePackageReader>());
        services.AddScoped<ITemplateImportStateReader>(sp => sp.GetRequiredService<TemplatePackageReader>());
        services.AddScoped<ITemplatePackageDraftWriter, TemplatePackageDraftWriter>(); // пакет шаблону (запис чернетки)
        services.AddScoped<IReportDatasetStore, ReportDatasetStore>(); // звітні набори: описи
        services.AddScoped<IDataLineageReader, DataLineageReader>(); // PI-FLOW-B (D-600): збір у графі й ланцюг колонки
        services.AddScoped<IReportDatasetViewGenerator, Reporting.ReportDatasetViewGenerator>();
        services.AddScoped<ICalcSubjectViewGenerator, Reporting.CalcSubjectViewGenerator>(); // ✎ calc-pi-2b: вʼюхи потоків rpt.cs_* // звітні набори: вʼюхи rpt.ds_*
        services.AddSingleton<ITemplateImportFaultProbe, NoTemplateImportFault>(); // шов тесту атомарності імпорту
        services.AddScoped<IUnitOfWork, UnitOfWork>();

        // Стеля таймауту команд перерахунку (діапазон 30–3600 с); глобальний `Database:CommandTimeoutSeconds` — для решти.
        services.AddSingleton(Jobs.RecalcCommandTimeoutPolicy.From(
            ReadInt(configuration, "Database:RecalcCommandTimeoutSeconds", 180)));
        services.AddScoped<IRecalcCommandTimeout, Jobs.RecalcCommandTimeout>();
        services.AddScoped<IAuditWriter, AuditWriter>();
        services.AddScoped<Jobs.FailedFormulaJobMarks>(); // the same for a job that ended without its result
        services.AddScoped<Jobs.ReaderMonthMarks>(); // fx-common-column-freshness: months that read a value of another month
        services.AddScoped<IDocumentMonthMarks>(sp => sp.GetRequiredService<Jobs.ReaderMonthMarks>()); // F46: a changed header
        services.AddScoped<IRowChangeAudit, RowChangeAudit>();
        services.AddScoped<IWorkflowStore, WorkflowStore>();
        services.AddScoped<IApprovedContentStore, ApprovedContentStore>();
        services.AddScoped<IApprovalOrder, ApprovalOrder>();
        services.AddSingleton(new ApprovedBindingSetCache(
            Math.Max(0, ReadInt(configuration, ApprovedBindingSetCache.LimitKey, ApprovedBindingSetCache.DefaultMaxItems))));
        services.AddScoped<ISheetEditGate, SheetEditGate>();
        services.AddSingleton(new SheetEditGatePolicy(TimeSpan.FromSeconds(Math.Clamp(
            ReadInt(configuration, "Database:SheetLockTimeoutSeconds", SheetEditGatePolicy.DefaultLockTimeoutSeconds),
            1, 300)))
        {
            OtherMonthsTimeout = TimeSpan.FromSeconds(Math.Clamp(
                ReadInt(configuration, "Database:SheetOtherMonthsTimeoutSeconds", SheetEditGatePolicy.DefaultOtherMonthsTimeoutSeconds), 0, 300)),
        });
        services.AddScoped<IDocumentVersionStore, DocumentVersionStore>();
        services.AddScoped<IDocumentVersionMigrationStore, DocumentVersionMigrationStore>();
        services.AddScoped<IApprovedMarkForecast, ApprovedMarkForecast>();
        services.AddScoped<IPeriodStore, PeriodStore>();
        services.AddScoped<IDocumentPeriodReopenStore, DocumentPeriodReopenStore>();
        services.AddScoped<ArchiveReadinessStore>();  // project-window (етап 7)
        services.AddScoped<IArchiveReadinessStore>(sp => sp.GetRequiredService<ArchiveReadinessStore>());
        services.AddScoped<IArchivedYearCheck>(sp => sp.GetRequiredService<ArchiveReadinessStore>());
        services.AddScoped<IArchiveTransferStore, ArchiveTransferStore>(); // P7a: факти нічного перенесення
        services.AddScoped<IArchiveRestoreQueue, ArchiveRestoreQueue>(); // P8a: черга повернень з архіву

        // ✎ B75: блокування рядків документа.
        services.AddScoped<IRowLockStore, RowLockStore>();
        services.AddScoped<IPermitHistoryStore, PermitHistoryStore>();
        services.AddScoped<IAuditReader, AuditReader>();
        services.AddScoped<ISubmittedSheetChangeStore, AuditReader>();
        services.AddScoped<IChangedInputStore, ChangedInputStore>();
        services.AddScoped<ISharedReadChanges, SharedReadChangesReader>();
        services.AddSingleton<ChangedCellMarkCache>();
        services.AddScoped<IChangedCellMarkStore, AuditReader>();
        services.AddScoped<IConsistencyIssueReader, ConsistencyIssueReader>();
        services.AddScoped<IDocumentStore, DocumentStore>();
        services.AddScoped<IDocumentAccessModeStore, DocumentAccessModeStore>(); // P-1129-ACCESS (порція 4)
        services.AddScoped<IProjectTemplateStore, ProjectTemplateStore>();   // B74 P3 (D-576)
        services.AddScoped<IThingNameStore, ThingNameStore>(); // names for a refusal, by number
        services.AddScoped<IProjectWindowStore, ProjectWindowStore>();       // project-window (етап 2)
        services.AddScoped<IProjectRolloverStore, ProjectRolloverStore>();   // project-window (етап 5)
        services.AddScoped<IProjectRolloverRecipientStore, Notifications.ProjectRolloverRecipientStore>(); // етап 6
        services.AddScoped<IPermitTaskStore, PermitTaskStore>(); // F295: "My tasks"
        services.AddSingleton<Catalogue.SystemCatalogueCache>(); // F400: what the system has
        services.AddScoped<ISystemCatalogueStore, Catalogue.SystemCatalogueStore>();
        services.AddScoped<IMyProjectTasksStore, MyProjectTasksStore>(); // етап 6: «Мої завдання»
        services.AddScoped<IArchiveNoticeStore, Notifications.ArchiveNoticeStore>(); // етап 7, порція 2 (P2)
        services.AddScoped<IDocumentDeletionStore, DocumentDeletionStore>();
        services.AddScoped<IProjectPurgeStore, ProjectPurgeStore>(); // ✎ 25.11: видалення проєкту з даними
        services.AddScoped<IRegistryDeletionStore, RegistryDeletionStore>(); // ✎ 29.11: архів і видалення довідника
        services.AddScoped<IRegistryBindingLock, RegistryBindingLock>(); // ✎ 29.11: прив'язка Lookup проти видалення довідника
        services.AddScoped<IDocumentPurgeStore, DocumentPurgeStore>(); // ✎ 29.11: видалення документа з даними
        services.AddScoped<IDocumentSheetCopyStore, DocumentSheetCopyStore>();
        services.AddScoped<IDocumentKeyStore, DocumentKeyStore>();
        services.AddScoped<IEditAssignmentStore, EditAssignmentStore>();
        services.AddScoped<IEditorSetStore, EditorSetStore>();
        services.AddScoped<IEditAssignmentManagementStore, EditAssignmentManagementStore>();
        services.AddScoped<IOwnerStandInStore, OwnerStandInStore>();
        services.AddScoped<IOwnerStandInQuery, OwnerStandInQuery>();
        services.AddScoped<IOrphanedEditAssignmentStore, OrphanedEditAssignmentStore>();
        services.AddScoped<ITableDiscussionStore, TableDiscussionStore>();
        services.AddScoped<ISheetChangeStore, SheetChangeStore>();
        services.AddScoped<IDocumentCalcStatusStore, DocumentCalcStatusStore>(); // D-577 (L3)
        services.AddScoped<IApprovalQueueStore, ApprovalQueueStore>();
        services.AddScoped<IStepApproverStore, StepApproverStore>();
        services.AddScoped<IColumnDefSearchStore, ColumnDefSearchStore>();
        services.AddScoped<ISearchStore, SearchStore>();
        services.AddScoped<IValidationResultStore, ValidationResultStore>();
        services.AddScoped<IProjectStore, ProjectStore>();
        services.AddScoped<IRegistryStore, RegistryStore>();
        services.AddScoped<IRegistryHierarchyStore, RegistryHierarchyStore>();
        services.AddScoped<INaeAfReader, Integration.PiAfNaeReader>();
        services.AddScoped<IRegistryEntryReferenceReader, Application.Permits.AirLimits.AirLimitsReferenceReader>();
        services.AddScoped<IRegistryImportProfileStore, RegistryImportProfileStore>();
        // ✎ no-hardcode-templates PR8: довідники НАЕ/регіонів/районів/речовин — за системною роллю (дані), код із налаштувань —
        // запасний шлях і ім'я при створенні.
        services.AddScoped(sp => Jobs.SystemRegistryRoles.Air(sp.GetRequiredService<EcrDbContext>(), configuration));
        services.AddScoped<Application.Permits.AirLimits.AirLimitsSettingsAccessor>();
        services.AddScoped<Application.RegistryImport.IRegistryImportTarget, Application.Permits.AirLimits.AirLimitsImportTarget>();
        services.AddScoped<Application.RegistryImport.IReferenceResolver, Application.Permits.AirLimits.NaeReferenceResolver>();
        services.AddScoped<Application.RegistryImport.IReferenceResolver, Application.Permits.AirLimits.SubstanceReferenceResolver>();
        services.AddScoped<IRegistryUseStore, RegistryUseStore>(); // RT-23b
        services.AddScoped<IRegistryFieldReaderStore, RegistryFieldReaderStore>(); // registry-retire-field
        services.AddScoped<IMethodologySourceReadStore, MethodologySourceReadStore>(); // no-hardcode PR3
        services.AddScoped<IRegistryImpactStore, RegistryImpactStore>(); // RT-25
        services.AddScoped<IMethodologyRegistryEdges, DocumentDependencies.MethodologyRegistryEdges>(); // B179 L1: єдиний читач методологій графа
        services.AddScoped<IDependencyGraphProvider>(sp => new DocumentDependencies.DependencyGraphProvider(
            sp.GetRequiredService<EcrDbContext>(),
            sp.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>(),
            sp.GetRequiredService<IFormulaEngine>(),
            sp.GetRequiredService<IMethodologyRegistryEdges>(),
            sp.GetRequiredService<CacheLifetimes>(),
            sp.GetRequiredService<DocumentDependencies.FormulaMentionCache>(), // B179 L1
            sp.GetRequiredService<IServiceScopeFactory>(), // b31: фонова перебудова графа у власному scope
            sp.GetService<Microsoft.Extensions.Logging.ILogger<DocumentDependencies.DependencyGraphProvider>>()));
        services.AddSingleton<DocumentDependencies.FormulaMentionCache>(); // b25: формули незмінних версій, що згадують DOCVALUE / довідник складу
        services.AddScoped(sp => Jobs.SystemRegistryRoles.Nae(sp.GetRequiredService<EcrDbContext>(), configuration));
        services.AddScoped<ISystemRegistryCodeReader, Jobs.SystemRegistryCodeReader>(); // no-hardcode PR9
        services.AddSingleton(Application.Registries.Nae.NaeAfPathRules.From(key => configuration[key]));
        services.AddScoped<IRegistryDraftStore, RegistryDraftStore>();
        services.AddScoped<IRegistryExternalKeyStore, RegistryExternalKeyStore>(); // FEATURE-REGISTRY-SYNC S2
        services.AddScoped<IUnitCatalog, UnitCatalog>();
        services.AddScoped<IUnitStore, UnitStore>();
        services.AddScoped<IWhereUsedStore, WhereUsedStore>();
        services.AddScoped<IUserPreferenceStore, UserPreferenceStore>();
        // PR4b (W6): methodology reads of calculation jobs cached per methodology revision, bounded by configuration.
        services.AddSingleton(_ => new MethodologyReadCache(
            long.TryParse(configuration[MethodologyReadCache.MaxBytesKey], System.Globalization.CultureInfo.InvariantCulture, out var maxBytes)
                ? maxBytes
                : MethodologyReadCache.DefaultMaxBytes));
        services.AddScoped<IMethodologyStore>(sp => new MethodologyStore(sp.GetRequiredService<EcrDbContext>())
        {
            ReadCache = sp.GetRequiredService<MethodologyReadCache>(),
        });
        services.AddScoped<IRowActivityFilterSource, RowActivityFilterSource>();
        services.AddScoped<IRuleCoverageReader, RuleCoverageReader>();
        services.AddScoped<IColumnPathMapper, ColumnPathMapper>();
        services.AddScoped<IMethodologyDraftStore, MethodologyDraftStore>();
        services.AddScoped<IMethodologyVersionDeletionStore, MethodologyVersionDeletionStore>();
        services.AddScoped<ITemplateVersionDiscardStore, TemplateVersionDiscardStore>();
        services.AddScoped<IConstantStore, ConstantStore>();
        services.AddSingleton<CalculationYearResultsCache>(); // CRY03: власне сховище зі стелею, сирі факти до звуження
        services.AddScoped<ICalculationResultStore, CalculationResultStore>();
        services.AddScoped<IArchivedCalculationSnapshot, ArchivedCalculationSnapshotStore>(); // P6: знімок обчислених значень архіву
        services.AddScoped<ICalcSubjectStore, CalcSubjectStore>(); // ✎ integ-calc-subject
        services.AddSingleton<CalcSubjectSupersededScanMemo>(); // fx-calc-subject-superseded-scan (MED-2 #1167)
        services.AddSingleton<CalcSubjectRegistryFactsCache>(); // ✎ огляд #1111 №2: записи довідників для штампів — раз на зміну
        services.AddScoped<CalcSubjectSyncStore>(); // ✎ integ-calc-pi-1: синк потоку й збережені рядки
        services.AddScoped<ICalcSubjectSyncStore>(sp => sp.GetRequiredService<CalcSubjectSyncStore>());
        services.AddScoped<ICalcSubjectRowSource>(sp => sp.GetRequiredService<CalcSubjectSyncStore>());
        services.AddScoped<ICalcSubjectStreamAdminStore, CalcSubjectStreamAdminStore>();
        services.AddScoped<ICalcSubjectReferenceRows, CalcSubjectReferenceRowStore>(); // ✎ calc-pi-2b: STREAMVALUE
        services.AddScoped<IScriptRuntimeStore, ScriptRuntimeStore>();
        services.AddScoped<IScriptMigrationStore, ScriptMigrationStore>();
        services.AddScoped<IVersionSourceReader, VersionSourceReader>();

        // CALC-RESULTS: огляд року читає той самий екземпляр сховища (правило актуального прогону — одне).
        services.AddScoped<ICalculationYearReader>(sp => (CalculationResultStore)sp.GetRequiredService<ICalculationResultStore>());
        services.AddScoped<ICalculationIssueStore, CalculationIssueStore>();
        services.AddScoped<ICalculationRowStatusStore, CalculationRowStatusStore>();
        services.AddScoped<ICalculationTraceReader, CalculationTraceReader>(); // ✎ D-565: кроки рядка й факт прогону
        services.AddScoped<IFormulaErrorStore, FormulaErrorStore>(); // ✎ C-1: стан помилок формул
        services.AddScoped<ICalculationBindingStore, CalculationBindingStore>();
        services.AddScoped<IBindingMonthStore, BindingMonthStore>();
        services.AddScoped<ITemplateConnectionStore, TemplateConnectionStore>();
        services.AddScoped<IPublicationOrder, PublicationOrder>();
        services.AddScoped<IOrphanScanner, OrphanScanner>();
        services.AddScoped(typeof(IRepository<,>), typeof(Repository<,>));

        // BulkCellLoader працює власним з'єднанням (SqlBulkCopy), тому рядок
        // підключення передається йому напряму, а не через DbContext.
        //
        // ⛔ `Database:BulkBatchSize`, не `Sql:BulkBatchSize` (`S-11`). Тут
        // розбіжність коштувала найдорожче: файл оголошує 50 000, читач із
        // чужим префіксом брав СВІЙ дефолт 5 000, і масове завантаження йшло
        // вдесятеро дрібнішими пакетами — без жодної ознаки ззовні. Дефолт
        // читача тепер дорівнює файлу (50 000): SqlBulkCopy стрімить рядки з
        // IDataReader, тож розмір пакета — межа транзакції, а не буфер у пам'яті.
        services.AddScoped(_ => new BulkCellLoader(
            connectionString, ReadInt(configuration, "Database:BulkBatchSize", 50_000)));

        // ⚠ Кеш метаданих — Scoped, а не Singleton, попри те що сам
        // IMemoryCache спільний: MetadataCache тримає EcrDbContext, а той
        // Scoped. Спільним лишається саме сховище кешу, тож ключ v{id}:r{rev}
        // працює між запитами так само (D-16).
        //
        // ⛔ `SizeLimit` НЕ задається, і це вибір, а не забудькуватість
        // (`RD-05`). До цього кроку тут був НАПІВСТАН: ліміту немає, а записи
        // несли `Size = …` разом із коментарями, що пояснювали неіснуючу
        // стелю. Вибрано другий бік розвилки — `Size` прибрано з усіх записів
        // `Caching/**`, бо ввімкнути ліміт звідси неможливо БЕЗПЕЧНО:
        // `MemoryCache` із `SizeLimit` кидає на КОЖНОМУ `Set` без `Size`, а
        // таких записувачів у це саме сховище двоє поза межами цього кроку —
        // `Security/SecurityStampValidator.cs` (перевірка штампа на кожен
        // запит, тобто шлях входу) і `Localization/UiStringCatalogStore.cs`.
        // Ліміт, увімкнений тут, поклав би вхід у систему — стеля пам'яті
        // ціною падіння автентифікації не є покращенням.
        //
        // ⚠ Пам'ять натомість тримає СТРОК: кожен запис у `Caching/**` має
        // абсолютну стелю життя (`Cache:*SlidingMinutes`, 15 хв довідники,
        // 5 с ревізія), тож безмежного зростання немає й без `SizeLimit`.
        // Увімкнення ліміту з `Size` в УСІХ записувачів процесу — окремий
        // крок, і він має починатися з тих двох файлів.
        services.AddMemoryCache();

        // ⚠ Singleton, і це несуча деталь: `MetadataCache` нижче — Scoped, і
        // словник «що зараз будується» мусить пережити окремий запит, інакше
        // зливати нічого (`RD-05`).
        services.AddSingleton<Caching.SingleFlight<TemplateVersionSnapshot>>();

        // ⚠ Строки кешів читаються ОДИН раз і передаються явною фабрикою, а не
        // через необов'язковий параметр конструктора: контейнер
        // Microsoft.Extensions.DependencyInjection значень за замовчуванням не
        // застосовує — він або резолвить параметр, або кидає. Дефолт у
        // сигнатурі лишається для прямих `new` (тести).
        services.AddSingleton(_ => CacheLifetimes.FromConfiguration(configuration));

        services.AddScoped<IMetadataCache>(sp => new MetadataCache(
            sp.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>(),
            sp.GetRequiredService<EcrDbContext>(),
            sp.GetRequiredService<CacheLifetimes>(),
            sp.GetRequiredService<Caching.SingleFlight<TemplateVersionSnapshot>>(),
            sp.GetRequiredService<Domain.Services.MonthColumnCodes>()));

        // ✎ RPT-STABLE Part B: часова шкала версій проєкту — ЄДИНА відповідь «яка версія за період».
        services.AddScoped<IProjectVersionTimeline>(sp => new ProjectVersionTimelineService(
            sp.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>(),
            sp.GetRequiredService<EcrDbContext>()));

        services.AddScoped<IColumnRenameMap, ColumnRenameMap>();

        // RPT-STABLE Part B: прапор переносу «з місяця» (типово вимкнено до B2).
        services.AddSingleton(new Ecr.Application.Documents.VersionMigration.VersionMigrationOptions(
            bool.TryParse(
                configuration[Ecr.Application.Documents.VersionMigration.VersionMigrationOptions.FromMonthEnabledKey],
                out var fromMonthEnabled) && fromMonthEnabled));

        // ⛔ `ITemplateStructure`/`CachedTemplateStructure` тут БІЛЬШЕ НЕМАЄ
        // (`Q-192`, `AR-06`, `unreachable-mechanisms.md` §4a). Порт існував
        // лише заради синхронного читання кешу в `ExtractDependencies`; після
        // `H-3` знімок приходить туди параметром, і викликати `.Get` стало
        // нікому — жодного виклику в `src/` не було. Разом із портом пішов
        // запис `rev:{id}` на кожен `GetAsync`, заведений під нього.

        // Рушій виразів. Парсер, обчислювач і сортувальник без стану —
        // Singleton; сам рушій теж, бо знімок бере з кешу, а не тримає.
        services.AddSingleton<Ecr.Expressions.Parsing.Parser>();
        services.AddSingleton<Ecr.Expressions.Evaluation.Evaluator>();
        services.AddSingleton<Ecr.Expressions.Graph.TopologicalSorter>();
        services.AddSingleton<Ecr.Expressions.Functions.FunctionRegistry>();
        services.AddSingleton<IFormulaEngine, Expressions.FormulaEngine>();

        // Безпека. AccessProfileCache — Singleton поверх IMemoryCache: профіль
        // будується раз на (користувач × SecurityStamp), і зміна штампа сама
        // дає новий ключ, тому інвалідація не потрібна (ФВ-6.7).
        services.AddSingleton(sp => new Caching.AccessProfileCache(
            sp.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>(),
            sp.GetRequiredService<CacheLifetimes>()));
        services.AddSingleton<IAccessProfileInvalidator>(sp => sp.GetRequiredService<Caching.AccessProfileCache>());
        services.AddSingleton<Caching.MonthMoveMemory>();
        services.AddSingleton<IRegistryEntryCache>(_ => new Caching.RegistryEntryCache(TimeProvider.System));
        services.AddSingleton<IPermitTaskSearch, PermitTaskSearch>();
        services.AddSingleton<IPermitTaskPlacesCache>(sp => new Caching.PermitTaskPlacesCache(
            TimeProvider.System,
            maxSharedBytes: Math.Max(1, ReadInt(
                configuration, Caching.PermitTaskPlacesCache.MaxSharedMegabytesKey, Caching.PermitTaskPlacesCache.DefaultMaxSharedMegabytes))
                * Caching.PermitTaskPlacesCache.Megabyte,
            logger: sp.GetService<ILogger<Caching.PermitTaskPlacesCache>>()));
        // ⛔ V-06: назовні — обгортка, що підставляє профіль суб'єкта під час
        // симуляції. `SimulationService` отримує САМУ службу: обгортці він
        // потрібен, і через обгортку утворилося б коло залежностей.
        // ✎ AC-45: обходи адміністратора всього — журнал запиту й одна подія безпеки з комітом дії (UnitOfWork).
        services.AddScoped<Application.Security.AdminBypassJournal>();
        services.AddScoped<Application.Security.AdminBypassRecorder>();
        services.AddScoped<AccessDecisionService>();
        services.AddScoped<Application.Security.IAccessDecisionService>(sp => new SimulationAwareAccessDecisionService(
            sp.GetRequiredService<AccessDecisionService>(),
            sp.GetRequiredService<ISimulationService>(),
            sp.GetRequiredService<Application.Common.ICurrentUser>()));
        services.AddSingleton<Application.Security.IPasswordHasher, PasswordHasher>();
        services.AddScoped<SecurityStampValidator>();
        services.AddScoped<SessionRevocations>(); // PT2-1: відкликання одного сеансу (вихід через бездіяльність)
        services.AddScoped<SelfStampRotation>();
        services.AddScoped<IUserStore>(sp => new UserStore(
            sp.GetRequiredService<EcrDbContext>(), sp.GetRequiredService<SelfStampRotation>()));
        services.AddScoped<Application.Ports.IEffectiveAccessStore, EffectiveAccessStore>();
        services.AddSingleton<Application.Ports.IPrincipalNameResolver, WindowsPrincipalNameResolver>();
        services.AddScoped<Application.Ports.IResourceNameResolver, ResourceNameResolver>();
        services.AddScoped<ISimulationService>(sp => new SimulationService(
            sp.GetRequiredService<EcrDbContext>(), sp.GetRequiredService<AccessDecisionService>()));

        // Каталог рядків інтерфейсу — Scoped через EcrDbContext; сам зріз
        // лежить у спільному IMemoryCache під ключем із версією (ФВ-14.9c).
        services.AddScoped<IUiStringCatalog, Localization.UiStringCatalogStore>();
        services.AddScoped<Application.Ports.INotificationOutbox, Integration.NotificationOutboxStore>();
        services.AddScoped<IWaitingValueStore, WaitingValueStore>();
        services.AddScoped<IWaitingIssueReader, WaitingIssueReader>();
        services.AddScoped<Jobs.WaitingValueSweep>();
        services.AddScoped<Application.Documents.Waiting.WaitingValueRecorder>();
        services.AddScoped<Application.Ports.ICellPatcher, Integration.IntegrationCellPatcher>();
        services.AddScoped<Application.Ports.ICoverageJournal, Integration.CoverageJournal>();
        services.AddScoped<Application.Ports.IMaterializeCollectedDataJob, Jobs.MaterializeCollectedDataJob>();
        services.AddSingleton<Jobs.SourceFoldMarks>();

        // HSE301:A4 — автоперерахунок після запису без людини (V-5 → D-174).
        // Без цього рядка `MaterializeCollectedDataJob` отримав би `null` у
        // необов'язковому параметрі й мовчки не ставив би перерахунку.
        services.AddScoped<Application.Ports.IRowMonthAnchors, Persistence.RowMonthAnchors>();
        services.AddScoped<Application.Ports.ICalculationTrigger, Application.Calculations.CalculationTrigger>();
        // HSE301:A4 — кінець

        // B80 N5: провалена чи скасована «залежні з затвердженими» повертає звичайний перерахунок, який покривала
        // (кличуть JobWorker і DbBackgroundJobScheduler.CancelAsync — лінивим резолвом, без циклу з тригером).
        services.AddScoped<Jobs.ApprovedDependentsFallback>();

        // ⛔ P0: технічний автор задач інтеграції (`svc-integration`). Сам
        // `JobActorScope` реєструє `Program.cs` разом з обгорткою
        // `ICurrentUser` — обидва мусять бути ОДНИМ екземпляром на scope.
        services.AddScoped<Jobs.IntegrationActor>();

        // Синк довідника (FEATURE-REGISTRY-SYNC S5): його ставить `CollectionJob`
        // для сутності з `RegistryDefId` — окремого коду в черзі немає.
        services.AddScoped<Jobs.IRegistrySyncJob, Jobs.RegistrySyncJob>();

        // ⚠ Планувальник тепер справжній. Quartz піднімається як hosted
        // service, а порт лишається тим самим: заміна на Hangfire, якщо ІБ
        // погодить LGPL, коштує день (D-09).
        services.AddQuartz(quartz =>
        {
            // Сховище в пам'яті: постійні розклади відновлюються при старті
            // (`RecurringScheduleService`), а разові задачі з черги перезапуску
            // процесу НЕ переживають. Це чинний стан, а не рішення `D-66` (те
            // про DDL і SQL Agent — `DIRECTIVE-14.md`, S-01); черга в базі —
            // рішення `D14-01`, ще не зроблене.
            quartz.UseSimpleTypeLoader();
            quartz.UseInMemoryStore();

            // ⛔ AN-116 (P1-06, режим Quartz): потоків пулу — `Jobs:Quartz:ThreadCount` (типово 16 замість
            // вбудованих 10). Самі по собі потоки не рятують: межу задач Excel тримає QuartzJobTypeLimiter
            // (відкладення без потоку), а більший пул дає місце перерахунку формул поруч із довгими зборами.
            quartz.UseDefaultThreadPool(pool => pool.MaxConcurrency = Jobs.QuartzJobTypeLimiter.ReadThreadCount(configuration));
        });

        // AN-116: межа одночасних задач Excel у режимі Quartz (той самий ключ, що й місця лейна excel у Database).
        // F1 (WW-02): діти розкладу перерахунку проєкту — не більше Jobs:Recalculation:FanOutMaxConcurrency (типово 4).
        services.AddSingleton(new Jobs.QuartzJobTypeLimiter(
            Jobs.JobLaneMap.ReadExcelMaxConcurrency(configuration),
            recalcFanOutMaxConcurrency: Jobs.QuartzJobTypeLimiter.ReadRecalcFanOutMaxConcurrency(configuration),

            // ✎ PERF-05 (D-564c): одна стеля на всі важкі перерахунки (Jobs:Recalculation:MaxConcurrent, типово 5).
            // ✎ CALC-ENGINE-PERF (крок 3): необов'язково — від ядер SQL (Jobs:Recalculation:MaxConcurrentPerSqlCores); не задано — 5.
            recalcMaxConcurrent: Jobs.QuartzJobTypeLimiter.ResolveRecalcMaxConcurrent(
                configuration, () => SqlCapabilitiesProbe.CpuCount(connectionString)))
        {
            // ✎ CALC-ENGINE-PERF (крок 1): запасна пауза повтору (Jobs:Quartz:LimitRetryDelayMs, типово 500 мс) — звільнене
            // місце будить голову черги саме, пауза лише страхує загублене розбудження.
            RetryDelay = Jobs.QuartzJobTypeLimiter.ReadRetryDelay(configuration),

            // ✎ CALC-ENGINE-PERF (крок 4): резерв місць для інтерактивних перерахунків (типово 0 — як було, D-564c).
            InteractiveReserved = Jobs.QuartzJobTypeLimiter.ReadInteractiveReserved(configuration),
        });

        // S1 review (MED): clock skew bound of the "written after the previous run" check (Jobs:Recalculation:CellChangeSkewSeconds).
        Jobs.RecalculationJob.ConfigureCellChangeSkew(configuration);
        Jobs.RecalculationJob.ConfigureLaterMonths(configuration);

        // PR5: budget of a chain step that continues in place (Jobs:Recalculation:StepBudgetMs; 0 - one month per step).
        Jobs.RecalculationJob.ConfigureStepBudget(configuration);

        // ✎ integ-recalc-source-skew (#1353, "no hardcode" rule): the limit and eviction share of the source-state fingerprint
        // cache come from configuration (Jobs:Recalculation:SourceStateCacheLimit / SourceStateCacheCompactionPercent).
        Persistence.DocumentSourceIssues.ConfigureStateCache(Persistence.DocumentSourceIssues.ReadStateCacheSettings(configuration));

        services.AddQuartzHostedService(options =>
        {
            // ⚠ Дочекатися завершення задач при зупинці. Убитий посеред
            // пакета перерахунок лишив би половину результатів записаними, і
            // жоден статус про це не сказав би.
            options.WaitForJobsToComplete = true;
        });

        // The wait above has no limit of its own: the stop ends with the limit of the host, whatever a job does.
        var quartzService = services.Single(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(QuartzHostedService));
        services[services.IndexOf(quartzService)] = ServiceDescriptor.Singleton<IHostedService>(sp => new Jobs.QuartzStopWithinLimit(
            ActivatorUtilities.CreateInstance<QuartzHostedService>(sp), sp.GetRequiredService<ISchedulerFactory>(),
            sp.GetRequiredService<ILogger<Jobs.QuartzStopWithinLimit>>()));

        // ⚠ Місток Quartz → IBackgroundJob. Transient, бо Quartz створює
        // екземпляр на кожен запуск; свій scope задача відкриває сама.
        services.AddTransient<Jobs.QuartzJobAdapter>();

        // ⚠ Scoped, а не Singleton: прогрес живе в itg.JobProgress, тобто в
        // DbContext, а той scoped. Singleton тримав би один контекст на всі
        // одночасні постановки в чергу.
        services.AddScoped(sp => new Jobs.QuartzJobScheduler(
            sp.GetService<ISchedulerFactory>(),
            sp.GetService<IJobProgressStore>(),
            sp.GetService<IClock>(),
            sp.GetService<ICorrelationIdAccessor>(),
            sp.GetService<Microsoft.Extensions.Logging.ILogger<Jobs.QuartzJobScheduler>>(),
            // N-5: коренева фабрика - відкладена перепостановка бере власний scope.
            sp.GetService<IServiceScopeFactory>(),
            // ✎ D-582: довговічний слід відкладених постановок (відновлення після перезапуску).
            sp.GetService<Jobs.QuartzDelayedJobStore>()));
        services.AddScoped<Jobs.QuartzDelayedJobStore>();

        // ✎ integ-recalc-coalesce (AC-3): позначки перерахунку, що лишились без прогону (процес зник), — знову в чергу.
        services.AddHostedService<Jobs.DocumentRecalcMarkSweeper>();

        // integ-recalc-self-heal (E1): recalculation intents written in the change's transaction; the dispatcher loop enqueues
        // them after the commit in both queue modes and retries a failed enqueue (Api only, like the mark sweeper).
        services.AddScoped<Jobs.RecalcOutbox>();
        services.AddScoped<IRecalcOutbox>(sp => sp.GetRequiredService<Jobs.RecalcOutbox>());
        services.AddHostedService<Jobs.RecalcOutboxService>();
        services.AddScoped<Jobs.LostRecalculations>();
        services.AddScoped<IRecalcIntentHandler, Jobs.MigrationRecalcIntentHandler>(); // A1
        services.AddScoped<IRecalcIntentHandler, Jobs.OpenedPeriodIntentHandler>(); // A2
        services.AddScoped<IRecalcIntentHandler>(sp => sp.GetRequiredService<Application.Calculations.MethodologyPublishedIntentHandler>()); // A3
        services.AddScoped<IRecalcIntentHandler, Jobs.MethodologyDocumentIntentHandler>(); // A3: one document and year
        services.AddScoped<IRecalcIntentHandler>(sp => sp.GetRequiredService<Application.Calculations.ChangedSettingsIntentHandler>()); // a binding or a row filter
        services.AddScoped<IRecalcIntentHandler>(sp => sp.GetRequiredService<Application.Templates.TemplateConnectedIntentHandler>()); // new result columns of a template
        services.AddScoped<IRecalcIntentHandler, Jobs.SourceApprovalIntentHandler>(); // A4
        services.AddScoped<IRecalcIntentHandler, Jobs.SourceStateIntentHandler>(); // another state of a source
        services.AddScoped<IRecalcIntentHandler, Jobs.MonthSwitchedIntentHandler>(); // a calculation that ended after its switch
        services.AddScoped<IRecalcIntentHandler, Jobs.DocumentPeriodsIntentHandler>(); // A1: rows changed without formulas; unlocked months
        services.AddScoped<IRecalcIntentHandler, Jobs.RegistryMonthMarkIntentHandler>(); // fx-registry-change-month-without-run

        // MI-02 (F1c): черга в базі. Порти реєструються завжди (fencing читає оренду
        // й у режимі Quartz — там вона null); виконавець і адаптер — лише за
        // `Jobs:Queue:Mode = Database`. Дефолт — Quartz до зеленого F1d.
        services.AddScoped<IJobQueue, Jobs.DbJobQueue>();
        services.AddScoped<Jobs.JobLeaseContext>();
        services.AddScoped<IJobLeaseContext>(sp => sp.GetRequiredService<Jobs.JobLeaseContext>());
        // Registration-time readers: an invalid value is reported by startup validation into the ECR log (MED-2).
        if (Jobs.DbBackgroundJobScheduler.ReadModeForRegistration(configuration) == Jobs.JobQueueMode.Database)
        {
            services.AddScoped<IBackgroundJobScheduler, Jobs.DbBackgroundJobScheduler>();

            // ✎ PERF-10 (D-564c): місце в черзі перерахунку й орієнтовний старт (GET /jobs/{id}, «Мої задачі»).
            services.AddScoped<IJobQueuePosition, Jobs.DbJobQueuePosition>();
            services.AddSingleton(new Jobs.JobWorkerOptions
            {
                Lanes = Jobs.JobLaneMap.ApiLanes(Jobs.JobLaneMap.ReadExecutorForRegistration(configuration)),

                // ✎ PERF-04 (D-564d): спільні місця воркера Api (Jobs:Api:MaxConcurrency, типово 4) — налаштовувані.
                MaxConcurrency = Jobs.JobWorkerOptions.ReadApiMaxConcurrency(configuration),

                // P1-06 (AN-109): перерахунок формул після PATCH має своє місце понад спільні чотири.
                // ✎ PERF-04: скільки таких місць — Jobs:Interactive:ReservedConcurrency (типово 1, поведінка як доти).
                ReservedLanes = Jobs.JobLaneMap.ApiReservedLanes,
                ReservedConcurrency = Jobs.JobWorkerOptions.ReadInteractiveReservedConcurrency(configuration),

                // AN-116: експорт/імпорт Excel — лише окремим циклом з власною межею (Jobs:Excel:MaxConcurrency),
                // не займає ні спільних місць, ні резерву перерахунку формул.
                SeparateLanes = Jobs.JobLaneMap.ApiSeparateLanes,
                SeparateConcurrency = Jobs.JobLaneMap.ReadExcelMaxConcurrency(configuration),

                // AN-13 D4: стеля відкладень — з конфігурації, не лише константа.
                MaxDeferral = Jobs.JobDeferral.ReadMaxDeferral(configuration),

                // ✎ CALC-ENGINE-PERF (черга в БД): запасне опитування — налаштовуване (Jobs:Queue:PollIntervalMs, типово 1 с).
                PollInterval = Jobs.JobWorkerOptions.ReadPollInterval(configuration),
            });
            services.AddHostedService<Jobs.JobWorker>();

            // B5.10: gauge ecr.jobs.queue_depth; кеш раз на N секунд, лише в Api
            // (ChildComposition прибирає цю службу з воркера пулу).
            services.AddSingleton(Jobs.JobQueueDepthOptions.Read(configuration));
            services.AddSingleton<Jobs.IJobQueueDepthSource, Jobs.DbJobQueueDepthSource>();
            services.AddHostedService<Jobs.JobQueueDepthSampler>();
        }
        else
        {
            services.AddScoped<IBackgroundJobScheduler>(sp => sp.GetRequiredService<Jobs.QuartzJobScheduler>());

            // ✎ perf-phase2: «N попереду» і в режимі Quartz — з черги чекаючих глобальної стелі перерахунків (у процесі).
            services.AddScoped<IJobQueuePosition>(sp => new Jobs.QuartzJobQueuePosition(sp.GetService<Jobs.QuartzJobTypeLimiter>()));

            // ⛔ L2-04: дренаж залишків черги після перемикання Database → Quartz
            // (runbook §10.1, deploy-ecr.ps1 -DisableWorker). Нові задачі йдуть у Quartz,
            // а рядки з Lane, що на мить перемикання стояли Queued (інкрементні формули,
            // перерахунки, імпорт) чи Running (дочірні вбито), інакше ніхто не виконав і не
            // закрив би: FailStale/SummarizeStale свідомо фільтрують Lane IS NULL, а Expire
            // кличе лише JobWorker. Рідке опитування — черга тут порожня майже завжди.
            services.AddSingleton(new Jobs.JobWorkerOptions
            {
                Lanes = JobLanes.All,
                PollInterval = Jobs.JobWorkerOptions.QuartzModeDrainPollInterval,

                // AN-13 D4: ту саму стелю бере й QuartzJobAdapter (з цих налаштувань).
                MaxDeferral = Jobs.JobDeferral.ReadMaxDeferral(configuration),
            });
            services.AddHostedService<Jobs.JobWorker>();
        }

        // ⚠ Задача реєструється як МАРКЕР IRecalculationJob, бо саме ним її
        // називає use-case. Без цього рядка `EnqueueAsync<IRecalculationJob>`
        // приймав би завдання, і не виконувалося б нічого.
        // ПРД-13: вимір бюджету перерахунку — і в Api, і в Ecr.Worker (обидва беруть це складання).
        services.AddSingleton(Jobs.RecalculationBudgetOptions.Read(configuration));
        services.AddSingleton<Jobs.RecalculationBudgetMonitor>();
        services.AddScoped<IRegistrySaves, Persistence.RegistrySaves>();
        services.AddScoped<IRecalculationJob, Jobs.RecalculationJob>();
        services.AddScoped<Jobs.IRecalculationCompletionHook, Jobs.SourceDocumentChangeHook>(); // B179 L2: зміна джерела за Any (обидві задачі перерахунку)
        services.AddScoped<IRecalculationRevalidation, Jobs.RecalculationRevalidation>(); // P-1204-ISSUES-ONE-SOURCE (C2): тиха перевірка після перерахунку
        services.AddScoped<IRevalidateDocumentJob, Jobs.RevalidateDocumentJob>(); // P-1204-ISSUES-ONE-SOURCE (огляд MED-4b): одна перевірка на (документ, місяць)
        services.AddSingleton<Jobs.SourceBindingGateCache>(); // B179 L2 perf: ворота хука джерела без бази (TTL + явне скидання)
        services.AddSingleton<ISourceBindingGateInvalidation>(sp => sp.GetRequiredService<Jobs.SourceBindingGateCache>());
        services.AddScoped<Jobs.SourceApprovalChangeTrigger>(); // B80 N2a → B179 L2: Approve/Reopen/видалення джерела за ApprovedOnly
        services.AddScoped<ISourceApprovalChangeTrigger>(sp => sp.GetRequiredService<Jobs.SourceApprovalChangeTrigger>());
        services.AddScoped<ISourceMonthApprovalGate>(sp => DocumentSourceMonthGate.Create(sp)); // B80 N2b: Submit/Approve споживача — лише з затвердженим місяцем джерела
        services.AddScoped<ISourceIssueReader>(sp => DocumentSourceMonthGate.Create(sp)); // B80 N4: проблеми джерела в панелі проблем розрахунку
        services.AddScoped<ISourceCascadePendingGate>(sp => new Jobs.SourceCascadePendingGate(
            sp.GetRequiredService<EcrDbContext>(), sp.GetRequiredService<Jobs.SourceBindingGateCache>(),
            sp.GetRequiredService<IDependencyGraphProvider>(), sp.GetRequiredService<IPeriodStore>(), sp.GetRequiredService<IClock>(),
            sp.GetService<Application.Common.ICurrentUser>(), sp.GetRequiredService<Jobs.PublishPlanProblems>(),
            sp.GetRequiredService<IBackgroundJobScheduler>(), sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<Jobs.SourceRefreshSettings>())); // F5: Submit/Approve споживача — не поки місяць чекає каскаду джерела (і ланок до нього)
        services.AddSingleton<Jobs.PublishPlanProblems>();
        // ✎ Прогноз каскаду — окремий екземпляр задачі (кеш читачів не ділиться з прогоном у тій самій області).
        services.AddScoped<Jobs.ISourceCascadePlanner>(sp => ActivatorUtilities.CreateInstance<Jobs.RecalculationJob>(sp));
        services.AddScoped<ISourceImpactAssessor, SourceImpactAssessor>(); // B80 N5 (D-554): вплив Approve/Reopen джерела на залежні + підтвердження
        services.AddSingleton<Jobs.BoundTablesCache>();   // D-577 (Q2): прив'язані таблиці в пам'яті (TTL 60 с)
        services.AddScoped<Jobs.EditAutoRecalculation>(); // D-577 (Q2): автоперерахунок методологій після правки
        services.AddScoped<IFormulaRecalculationJob, Jobs.FormulaRecalculationJob>();
        // WW-03: постановка перерахунку в періоди-читачі (міжперіодні посилання).
        services.AddScoped<Jobs.CrossPeriodFanOut>();

        // ⚠ Кожна задача реєструється ПО ТИПУ: QuartzJobAdapter резолвить її
        // за повним іменем із JobDataMap. Незареєстрована задача приймалася б
        // у чергу і не виконувалася б — черга без виконавця ззовні виглядає
        // як «дуже довго рахує».
        services.AddScoped<Jobs.OrphanScanJob>();
        services.AddScoped<IOrphanScanJob, Jobs.OrphanScanJob>();
        services.AddScoped<Jobs.PeriodStateJob>();

        // ⚠ Матеріалізація PI з місця переходу періоду в Open/Grace — її кличуть
        // `PeriodStateJob` і `ActivateProjectHandler` після коміту.
        services.AddScoped<IMaterializationScheduler, Jobs.MaterializationScheduler>();

        // ✎ D-575: перерахунок документів періоду, що вийшов зі Scheduled — `PeriodStateJob` і зміна політики зсувів.
        services.AddScoped<Jobs.OpenedPeriodRecalculation>();
        services.AddScoped<IOpenedPeriodRecalculation>(sp => sp.GetRequiredService<Jobs.OpenedPeriodRecalculation>());
        services.AddScoped<IUnlockedMonthRecalculation, Jobs.UnlockedMonthRecalculation>();
        services.AddScoped<IProjectMonthsRecalculationJob, Jobs.ProjectMonthsRecalculationJob>();
        services.AddScoped<Jobs.ArchiveJob>();
        services.AddScoped<Jobs.ConsistencyCheckJob>();
        services.AddScoped<Jobs.PartitionCheckJob>();
        services.AddScoped<Jobs.ReportRetentionJob>();
        services.AddScoped<Jobs.DatasetRangeCheckJob>();
        services.AddScoped<Jobs.SubmissionSnapshotRetentionJob>();
        services.AddScoped<Jobs.SupersededResultsSweepJob>();

        // D-476 / D-610: разовий імпорт складу газу FLERT → STREAM/STREAM_CASE/GAS_COMPOSITION (власник — ECR).
        services.AddScoped<Jobs.FlertRegistryProvisioner>();
        services.AddSingleton(_ => new Jobs.FlaringRegistrySeedSource(null, Jobs.FlaringSeedDefaults.From(key => configuration[key]))); // fx-flert-stream-ids: рядки факелів — локальний файл поза git
        services.AddScoped<Jobs.FlaringRegistryProvisioner>(); // SGF-flaring §5.7: FLARE_LOCATION, LP_SOUR_SPLIT, TOX_GAS_STREAM
        services.AddScoped<Jobs.FlertCompositionSyncJob>();
        services.AddScoped<IGasCompositionProvisioning, Jobs.GasCompositionProvisioning>();
        services.AddScoped<IGasCompositionStore, GasCompositionStore>();
        services.AddScoped<IGasCompositionWriter, GasCompositionWriter>();
        services.AddScoped<Jobs.NotificationJob>();

        // ⚠ Розсилка черги — окремий компонент, бо відправників двоє: зведення
        // за розкладом і негайний алерт про відмову джерела в автентифікації
        // (`H-20`). Дві копії логіки «кому і як пішов лист» розійшлися б у
        // тому, що найважче помітити, — у тому, кому лист НЕ пішов.
        services.AddScoped(sp => new Integration.OutboxDispatcher(
            sp.GetRequiredService<EcrDbContext>(),
            sp.GetRequiredService<IClock>(),
            sp.GetRequiredService<INotificationSender>(),
            sp.GetService<Microsoft.Extensions.Logging.ILogger<Integration.OutboxDispatcher>>(),
            Jobs.OutboxRetryJob.ExpiryFrom(configuration)));
        services.AddScoped<Jobs.OutboxRetryJob>(); // fx-notify-outbox-retry: періодичний прохід черги

        // ✎ D-451: разове «відправити зараз» листів аркуша — за маркером, як решта задач черги.
        services.AddScoped<IOutboxFlushJob, Jobs.OutboxFlushJob>();

        // ⛔ Відправник за замовчуванням НЕ доставляє і не вдає, що доставив:
        // транспорт — рішення замовника (`P-13`). Реєстрація потрібна, щоб
        // задача створювалася; вона бачить `IsConfigured = false` і лишає
        // події в черзі.
        // ⚠ Відправник обирається ЗА КОНФІГУРАЦІЄЮ, а не прапорцем збірки:
        // контур без пошти і контур із поштою — це те саме розгортання з
        // різними змінними (`D-124`). Без `ECR_Smtp__Host` лишається
        // «не налаштовано», і черга накопичує, замість тихо губити події.
        // ✎ D-263: відправник реєструється ЗАВЖДИ — налаштування SMTP тепер можуть прийти з БД
        // (адмін-налаштування), а не лише з `Smtp:*`. «Не налаштовано» він повідомляє сам
        // (`IsConfigured`), і події лишаються в черзі.
        services.AddSingleton<Integration.SmtpNotificationSender>();
        services.AddSingleton<INotificationSender>(sp => sp.GetRequiredService<Integration.SmtpNotificationSender>());
        services.AddSingleton<ISmtpSettingsCache>(sp => sp.GetRequiredService<Integration.SmtpNotificationSender>());
        services.AddSingleton<Notifications.SmtpPasswordProtector>();
        services.AddSingleton<ISmtpPasswordProtector>(sp => sp.GetRequiredService<Notifications.SmtpPasswordProtector>());
        services.AddScoped<ISmtpSettingsStore, Notifications.SmtpSettingsStore>();

        // P-1126-SRCCRED: пароль джерела під DataProtection (власне призначення); адаптери бачать лише порт.
        services.AddSingleton<IDataSourceCredentialResolver, Integration.DataSourceCredentialResolver>();
        services.AddScoped<IDataSourceCredentialRejections, Integration.DataSourceCredentialRejections>();

        // D-471: вихід після бездіяльності — значення в `sys_ecr.SystemSetting`, межа з коротким кешем.
        services.AddScoped<ISessionSettingsStore, Security.SessionSettingsStore>();
        services.AddSingleton<IIdleTimeoutPolicy, Security.IdleTimeoutPolicy>();
        services.AddSingleton<IProjectWindowDefaults, Caching.ProjectWindowDefaults>(); // project-window: Projects.WindowOffsetDays
        // integ-job-windows-screen: час фонових задач з екрана — наживо (кеш 60 с), розклади переставляє звірник.
        services.AddScoped<IJobWindowStore, JobWindowStore>();
        services.AddSingleton<IJobWindowSettings, Caching.JobWindowSettings>();
        services.AddSingleton<IJobWindowRescheduler, Jobs.JobWindowRescheduler>();
        services.AddSingleton<IMaintenanceWindow, Maintenance.MaintenanceWindowStore>(); // P3: пауза вікна обслуговування

        // BE-33. ⛔ Перелік хостів вебхука — лише з конфігурації процесу:
        // порожній перелік означає «жоден вебхук не приймається».
        services.AddScoped<INotificationStore, Notifications.NotificationStore>();
        services.AddSingleton<INotificationSecretProtector, Notifications.DataProtectionNotificationSecretProtector>();
        services.AddSingleton(new Application.Notifications.WebhookUrlPolicy(
            (configuration["Notifications:WebhookAllowedHostSuffixes"] ?? string.Empty).Split(';', ',')));

        // BE-34. Диспетчер каналів і відправники транспортів.
        // ⚠ Відправники реєструються як КОЛЕКЦІЯ (`IEnumerable<INotificationChannelSender>`):
        // диспетчер обирає за транспортом каналу, а незареєстрований транспорт
        // дає рядок `Failed` у журналі доставок, не тишу.
        services.AddScoped<INotificationDispatchStore, Notifications.NotificationDispatchStore>();
        services.AddScoped<Notifications.NotificationDispatcher>();

        // ✎ D-451: факти й кандидати адресних листів аркуша (подано/повернуто).
        services.AddScoped<ISheetWorkflowMailStore, Notifications.SheetWorkflowMailStore>();
        services.AddScoped<INotificationChannelSender, Notifications.TeamsWebhookSender>();

        // ⚠ SMTP-канал іде поверх транспорту ПРОЦЕСУ, вибраного вище: адресатів
        // дає канал, сервер і облікові дані — конфігурація. Без цього рядка
        // кожне правило на SMTP-канал лишало б рядок `Failed` «відправника не
        // зареєстровано» — чесний, але марний.
        services.AddScoped<INotificationChannelSender, Notifications.SmtpChannelSender>();

        // ⛔ Іменований клієнт, а не `new HttpClient`: власноруч створений тримає
        // з'єднання після зміни DNS. Таймаут виставляє САМ відправник
        // (`TeamsWebhookSender.Timeout`) — тут лише реєстрація фабрики, щоб
        // забута тут лямбда не могла мовчки повернути типові 100 секунд.
        services.AddHttpClient(Notifications.TeamsWebhookSender.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(Notifications.TeamsWebhookSender.CreateHandler); // S9: без редиректів

        // ⚠ Задачі, які use-case називає МАРКЕРОМ, реєструються ще й за ним:
        // `EnqueueAsync<ICollectionJob>` кладе в JobDataMap повне імʼя
        // саме маркера, і без цієї реєстрації адаптер Quartz не знайшов би
        // виконавця — черга приймала б завдання і не робила нічого.
        services.AddScoped<ICollectionJob, Jobs.CollectionJob>();

        // HSE301 A5b: синк подій джерела в рядки таблиць. Ставить його `CollectionJob` (сутність із
        // активним `SourceEventMap`) — за маркером, як решту задач у черзі.
        services.AddScoped<ISourceEventSyncJob, Jobs.SourceEventSyncJob>();

        // D-464: стеля сторінок (`Collection:MaxEventPages`) і нарізка читання подій (`PiSqlClient:EventQueryChunk`).
        services.AddSingleton(Jobs.SourceEventSyncOptions.From(configuration));
        services.AddScoped<Application.Calculations.Subjects.ICalcSubjectRunJob, Jobs.CalcSubjectRunJob>(); // ✎ integ-calc-subject
        // ✎ PERF-1: прогін потоку — окремий маркер лейна recalc (JobLaneMap); резолвиться й у дочірньому процесі воркера.
        services.AddScoped<Application.Calculations.Subjects.ICalcSubjectStreamRunJob, Jobs.CalcSubjectStreamRunJob>();
        services.AddScoped<Application.Calculations.Subjects.ICalcSubjectSyncJob, Jobs.CalcSubjectSyncJob>(); // ✎ integ-calc-pi-1
        services.AddScoped<Application.Sources.Deletion.ISourceDeletionPurgeJob, Jobs.SourceDeletionPurgeJob>(); // ✎ integ-source-delete-cascade
        services.AddScoped<ICalcSubjectSourceLock, Jobs.CalcSubjectSourceLock>(); // ✎ integ-pi-sync-own-query (D-32)
        // ✎ integ-flert-ui (AC-4): перерахунок суб'єктів за зміною складу — маркер (постановка після правки складу) і клас (розклад).
        services.AddScoped<Jobs.CalcSubjectCompositionJob>();
        services.AddScoped<Application.Calculations.Subjects.ICalcSubjectCompositionJob, Jobs.CalcSubjectCompositionJob>();
        services.AddScoped<IFlertCompositionSyncJob, Jobs.FlertCompositionSyncJob>(); // D-610: «Імпортувати з FLERT» (разово)
        services.AddScoped<IFlertSyncStatusReader, Jobs.FlertSyncStatusReader>();
        services.AddScoped<IRegistryImpactRecalculationJob, Jobs.RegistryImpactRecalculationJob>(); // RT-25: батьківська задача перерахунку зачеплених

        // HSE301:A1 — підтягування значень PI за вікном рядка (§4.4). Задачу ставить хук запису комірок
        // (`IRowWindowTrigger` у `PatchCellsHandler`) і щогодинний `RowWindowRefetchJob` (конкретний клас — як
        // `PeriodStateJob`, ставиться розкладом у `RecurringScheduleService`). Знімок колонок вікна — одиночка:
        // хук питає його на кожен запис комірок.
        services.AddScoped<IRowWindowFetchJob, Jobs.RowWindowFetchJob>();
        services.AddScoped<ISourceRefreshJob, Jobs.SourceRefreshJob>();
        services.AddScoped<ISourceRefreshStore, SourceRefreshStore>();
        services.AddSingleton(Jobs.SourceRefreshSettings.Read(configuration));
        services.AddScoped<Jobs.RowWindowRefetchJob>();
        services.AddScoped<Jobs.ProjectRolloverJob>(); // project-window (етап 5b): щогодинний перехід року
        services.AddScoped<Jobs.ProjectAutoArchiveJob>(); // project-window (етап 7): автопозначка архіву, типово вимкнена
        services.AddScoped<Jobs.ArchiveTransferJob>(); // P7a: нічний диригент перенесення року в архів
        // ✎ integ-archive-test-trigger: той самий диригент за маркером (ручний запуск, лише тестові стенди) і його ключі.
        services.AddScoped<IArchiveTransferJob, Jobs.ArchiveTransferJob>();
        services.AddSingleton(sp => Application.Projects.Archive.ArchiveTransferManualRunOptions.Read(
            key => sp.GetRequiredService<IConfiguration>()[key]));
        services.AddSingleton<Application.Ports.IRowWindowColumnIndex, Jobs.RowWindowColumnIndex>();
        services.AddScoped<Application.Ports.IRowWindowTrigger, Application.Integration.RowWindowTrigger>();
        // HSE301:A1 — кінець

        // ⚠ Та сама задача, що вже зареєстрована по типу вище: нічний розклад
        // ставить її конкретним класом, а `POST /consistency/run` — маркером
        // (`BE-30`). Без цього рядка ручний прогін приймався б у чергу й не
        // виконувався б — черга без виконавця ззовні виглядає як «дуже довго».
        services.AddScoped<IConsistencyCheckJob, Jobs.ConsistencyCheckJob>();

        services.AddScoped<IExcelExportJob, Jobs.ExcelExportJob>();
        services.AddScoped<IExcelImportJob, Jobs.ExcelImportJob>();
        services.AddScoped<IMigrateDocumentVersionJob, Jobs.MigrateDocumentVersionJob>();
        services.AddScoped<IUnarchiveProjectJob, Jobs.UnarchiveProjectJob>();

        // Сховища Етапу 5.
        services.AddSingleton<JobStartDelayCache>();
        services.AddScoped<IJobProgressStore, JobProgressStore>();
        services.AddScoped<IJobRunHistoryReader, JobRunHistoryReader>();
        services.AddSingleton<HealthCountCache>(); // кеш sources.failed на 60 с (на хост)
        services.AddScoped<ISystemHealthStore, SystemHealthStore>();
        services.AddScoped<ICollectionStore, CollectionStore>();
        services.AddScoped<ISourceDryRunStore, SourceDryRunStore>(); // integ-pi-source-wizard lane 4
        services.AddScoped<ISourceEventMapStore, SourceEventMapStore>();
        services.AddScoped<IMonthlyEventTables, MonthlyEventTablesReader>(); // F337
        services.AddScoped<IRowWindowMapStore, RowWindowMapStore>(); // HSE301 A1
        services.AddScoped<ICellSourceBindingStore, CellSourceBindingStore>(); // D-603
        services.AddScoped<IFieldMapConversionStore, FieldMapConversionStore>(); // D-603 крок 10
        services.AddScoped<IProjectVersionPath, ProjectVersionPaths>(); // F187
        services.AddScoped<ICellFillers, CellFillers>();
        services.AddScoped<ICellBindingCarryStore, CellBindingCarryStore>(); // F342
        services.AddScoped<ICollectionScheduleStore, CollectionScheduleStore>();
        services.AddScoped<IDataSourceStore, DataSourceStore>();
        services.AddScoped<ICollectionRunReader, CollectionRunReader>();
        services.AddScoped<Ecr.Application.Sources.IMappingPreviewStore, MappingPreviewStore>();
        services.AddScoped<Ecr.Application.Integration.RawData.IRawDataReader, RawDataReader>(); // D-463
        services.AddScoped<Ecr.Application.Integration.RawData.ICellSourceStore, CellSourceStore>(); // D-463
        services.AddScoped<Ecr.Application.Integration.RawData.ISourceEventViewStore, SourceEventViewStore>(); // D-465
        services.AddScoped<IStyleCatalog, StyleCatalog>();
        services.AddScoped<IConditionalFormatStore, ConditionalFormatStore>();
        services.AddSingleton<IReportViewStatus, Reporting.ReportViewStatus>();
        services.AddSingleton<OverrideMarkRepairStatus>();
        services.AddSingleton<IManualMarkProtection, ManualMarkProtection>();
        services.AddScoped<IReportViewGenerator, Reporting.ReportViewGenerator>();

        // ✎ P-4b (D-479): вʼюхи SSRS після публікації — фоновою задачею злиття на шаблон (лейн Default, процес Api:
        // стан картки `reportviews` — singleton у тому самому процесі).
        services.AddScoped<IReportViewsJob, Jobs.ReportViewsJob>();
        services.AddScoped<IRegistryUseCompletionJob, Jobs.RegistryUseCompletionJob>();
        services.AddSingleton<ISecretProvider, ConfigurationSecretProvider>();
        services.AddSingleton<Ecr.Application.Ports.IEndpointNetwork, Integration.EndpointNetwork>();

        // ⚠ Diff імпорту живе в РОЗПОДІЛЕНОМУ кеші: перегляд і застосування —
        // два запити, і другий може потрапити на інший інстанс.
        services.AddDistributedSqlServerCache(cache =>
        {
            cache.ConnectionString = connectionString;
            cache.SchemaName = configuration["Cache:SchemaName"] ?? "dbo";
            cache.TableName = configuration["Cache:TableName"] ?? "Cache";
        });

        services.AddScoped<IImportPreviewStore, ImportPreviewStore>();
        services.AddScoped<IExportStore, ExportStore>();

        // ── FEATURE-REGISTRY-TABLES: append-only блоки треків (RT-01) ──
        // Крок дописує реєстрації ЛИШЕ під свій маркер; власники —
        // docs/build/FEATURE-REGISTRY-TABLES.md §9.0 і §9.1.
        // RT: keys
        services.AddScoped<IRegistryKeyStore, RegistryKeyStore>(); // RT-10a

        // RT: data
        services.AddScoped<IRegistryRowsQuery, RegistryRowsQuery>(); // RT-13

        // RT: expressions
        // RT-22; HSE400: склад газу LAND_HSE400_COMPOSITION за прапором читається з документа, а не з довідника.
        services.AddScoped<RegistrySnapshotLoader>();
        services.AddSingleton<SourceDocumentCompositionCache>(); // PERF-11
        services.AddScoped<IYearEditWindowFacts, YearEditWindowFacts>(); // b14 D-579: вікно року — правка й перерахунок
        services.AddScoped<IRegistrySnapshotLoader>(sp => sp.GetRequiredService<RegistrySnapshotLoader>()); // P4: без шару підміни складу HSE400

        // ✎ hse400-direct-ref P1: DOCVALUE — документ HSE400 ПРОЄКТУ документа прогону (той самий кеш PERF-11, область з проєктом).
        services.AddScoped<ISourceDocumentValues>(sp => new SourceDocumentReader(
            sp.GetRequiredService<EcrDbContext>(),
            sp.GetRequiredService<ICalculationResultStore>(),
            sp.GetRequiredService<SourceDocumentCompositionCache>(),
            sp.GetService<Microsoft.Extensions.Logging.ILogger<SourceDocumentCompositionReader>>()));

        // PERMITS: types — типи дозволів над реєстрами (PM-03)
        services.AddScoped<IPermitTypeStore, PermitTypeStore>();
        services.AddScoped<IPermitListStore, PermitListStore>(); // PM-08e
        services.AddScoped<IPermitGroupStore, PermitGroupStore>(); // PRMG: групи типів як ціль Lookup
        services.AddScoped<IDocumentSourceStore, DocumentSourceStore>(); // P4
        services.AddScoped<IPermitDataMonthsReader, PermitDataMonthsReader>(); // rule (h): months with data of a document
        services.AddSingleton<IPermitRegistryIndex, PermitRegistryIndex>(); // rule (h): permit-type targets, in memory (hot PATCH path)

        // PERMITS: permits — екземпляри дозволів (PM-04)
        services.AddScoped<IPermitStore, PermitStore>();
        // PERMITS: bindings — прив'язки таблиць аркуша до дозволів (PM-09)
        services.AddScoped<IPermitBindingStore, PermitBindingStore>();

        // PERMITS: runtime — рядки й заблоковані ліміти документа з дозволу (PM-10); RowStore кличе його на створенні екземплярів
        services.AddScoped<Application.Permits.Bindings.IPermitBindingService, PermitBindingService>();

        // Прогрів кешу метаданих на старті (B01 §6.3, крок 7).
        services.AddScoped<MetadataWarmup>();

        // ⚠ Доменні сервіси — Singleton: вони не мають стану і не тримають
        // з'єднань. Без цих двох рядків не створювалися б ані PeriodStateJob,
        // ані збирач PI AF — а побачити це можна було б лише на живому старті.
        services.AddSingleton<Domain.Services.UnitConverter>();
        services.AddSingleton<Domain.Services.PeriodStateCalculator>();

        services.AddSingleton<ISqlCapabilities>(_ => new SqlCapabilitiesProbe());

        // The moments that programs on different machines compare with each other follow the clock of the database.
        services.AddSingleton(_ => new DatabaseClock(new SystemClock()));
        services.AddSingleton<IClock>(sp => sp.GetRequiredService<DatabaseClock>());

        // ⚠ IExternalDataSink НЕ реєструється: його не існує (D-44).
        return services;
    }

    /// <summary>
    /// Ціле число з конфігурації або значення за замовчуванням.
    /// </summary>
    /// <remarks>
    /// Власний зчитувач замість <c>GetValue&lt;T&gt;</c>: той живе в пакеті
    /// <c>Configuration.Binder</c>, а `Ecr.Infrastructure` посилається лише на
    /// <c>Configuration.Abstractions</c>. Тягнути пакет заради двох чисел —
    /// гірше, ніж три рядки розбору.
    /// </remarks>
    /// <summary>
    /// Рядок підключення з <c>Max Pool Size</c> = <paramref name="maxPoolSize"/>, якщо в ньому самому
    /// розміру пулу не задано; задане адміністратором не чіпається.
    /// </summary>
    /// <param name="connectionString">Рядок підключення.</param>
    /// <param name="maxPoolSize">Розмір пулу за замовчуванням.</param>
    /// <returns>Рядок підключення.</returns>
    /// <remarks>
    /// ⚠ <c>Min Pool Size</c>, більший за дефолт, піднімає й стелю до себе — інакше SqlClient
    /// відмовив би рядку («Min Pool Size більший за Max Pool Size»).
    /// </remarks>
    public static string WithDefaultMaxPoolSize(string connectionString, int maxPoolSize)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPoolSize, 1);

        var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connectionString);
        if (builder.ShouldSerialize("Max Pool Size"))
        {
            return connectionString;
        }

        builder.MaxPoolSize = Math.Max(maxPoolSize, builder.MinPoolSize);
        return builder.ConnectionString;
    }

    /// <summary>
    /// Рядок підключення з <c>Application Name</c> = <paramref name="applicationName"/>, якщо в ньому самому
    /// імені не задано; задане адміністратором не чіпається (PSS-03).
    /// </summary>
    /// <param name="connectionString">Рядок підключення.</param>
    /// <param name="applicationName">Ім'я за замовчуванням.</param>
    /// <returns>Рядок підключення.</returns>
    public static string WithDefaultApplicationName(string connectionString, string applicationName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationName);

        var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connectionString);
        if (builder.ShouldSerialize("Application Name"))
        {
            return connectionString;
        }

        builder.ApplicationName = applicationName;
        return builder.ConnectionString;
    }

    private static int ReadInt(IConfiguration configuration, string key, int fallback)
        => int.TryParse(configuration[key], System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;
}

