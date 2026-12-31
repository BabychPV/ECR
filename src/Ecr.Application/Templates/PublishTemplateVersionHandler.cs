using Ecr.Application.Calculations.RegistryReads;
using Ecr.Application.Ports;
using Ecr.Application.Errors;
using Ecr.Application.Templates.Dto;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace Ecr.Application.Templates;

/// <summary>
/// Публікує версію шаблону. Це найважливіша операція конфігуратора: після неї
/// структура заморожена, а всі перевірки, які можна зробити наперед, уже
/// зроблені.
/// </summary>
/// <remarks>
/// Публікація або проходить цілком, або відхиляється з переліком проблем.
/// Часткова публікація неможлива за побудовою.
/// </remarks>
public sealed partial class PublishTemplateVersionHandler(
    IRepository<Domain.Entities.Configuration.TemplateVersion, int> versions,
    ITemplateVersionStore versionStore,
    IFormulaEngine formulaEngine,
    ICalculationBindingStore calculationBindings,
    IMetadataCache metadataCache,
    IUnitCatalog unitCatalog,
    Security.IAccessDecisionService access,
    Common.ICurrentUser currentUser,
    IAuditWriter audit,
    IUnitOfWork uow,
    IClock clock,
    IReportViewGenerator reportViews,
    ILogger<PublishTemplateVersionHandler>? logger = null,
    IReportViewStatus? viewStatus = null,
    IRegistryStore? registries = null,
    Permits.Groups.IPermitGroupResolver? permitGroups = null,
    // ✎ P-4b (D-479): вʼюхи SSRS — фоновою задачею злиття на шаблон. `null` — збирання без черги (тести, інструменти):
    // тоді вʼюхи будуються синхронно після коміту, як до D-479.
    IBackgroundJobScheduler? jobs = null,
    // ✎ B179 L3: відмова на новий цикл залежностей документів; `null` — збирання без графа (тести, інструменти).
    IDependencyGraphProvider? dependencyGraph = null,
    // ✎ hse400-direct-ref P1 (AC-5): шаблони-джерела для перевірки DOCVALUE; `null` — перевірки структури джерела немає.
    ISourceDocumentValues? sourceDocuments = null,
    // fx-publish-connects-columns: `null` (assembly without it: tools, tests) - nothing is connected.
    TemplateOutputConnector? connector = null,
    // fx-registry-use-complete: which registries the formulas read; null - an assembly without the store (tests, tools).
    IRegistryUseStore? registryUses = null,
    // publish-both-at-once: null (tests, tools) - no other publication runs beside this one.
    IPublicationOrder? order = null,
    // Bindings of permit tables that read a registry field; null (tests, tools) - they are not asked.
    IRegistryFieldReaderStore? fieldReaders = null)
{
    /// <summary>Право на публікацію версії шаблону (`02-contracts.md` §9).</summary>
    public const string Permission = "Template.Publish";

    /// <summary>Виконує публікацію.</summary>
    /// <param name="templateVersionId">Версія.</param>
    /// <param name="userId">Хто публікує.</param>
    /// <param name="reason">
    /// Причина публікації; обов'язкова (той самий патерн, що й
    /// <c>PublishMethodologyHandler.HandleAsync</c>, ФВ-14.7). Потрапляє в
    /// журнал публікацій — раніше тут завжди писався літерал
    /// <c>"Publish"</c>, однаковий для кожного виклику.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="Errors.BusinessRuleException">
    /// Валідація не пройдена; у <c>Details</c> — перелік діагностик. Порожня
    /// причина відхиляється тим самим кодом до початку діагностик структури.
    /// </exception>
    /// <returns>Which result columns the publication connected to methodologies, which stay empty and why, and which formulas combine different units.</returns>
    public async Task<TemplateConnectionsDto> PublishAsync(int templateVersionId, int userId, string reason, CancellationToken ct)
    {
        await ListTemplatesHandler
            .RequireAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);

        // ⛔ Причина перевіряється ПЕРШОЮ, до діагностик структури — так само,
        // як `PublishMethodologyHandler` перевіряє `effectiveFrom` до diff і
        // золотого набору. Без цього версія публікувалася б із порожньою
        // причиною, поки формули справні, і відмова прийшла б лише тоді, коли
        // хтось додав у версію дефект структури, — випадково, а не системно.
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new BusinessRuleException(
                "ECR-TMPL-0422",
                "Публікацію відхилено: причина обов'язкова — порожній рядок нічого не "
                + "пояснює тому, хто за рік питає, чому цю версію ввели в обіг.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-TMPL-0422.publishReasonRequired" });
        }

        // ⛔ C5: УСЯ публікація — одна транзакція, і перша її дія — блок рядка
        // версії. Доти знімок для перевірок читався без жодного блоку, а
        // перехід стану комітився окремо, пізніше: колонка чи формула,
        // закомічена паралельною правкою чернетки між цими моментами, лягала
        // в опубліковану версію неперевіреною, а `cfg.FormulaDependency` про
        // нову формулу не знав. Тепер правка, що почалася раніше, комітиться
        // до читання знімка й потрапляє в перевірки; правка, що прийшла
        // пізніше, чекає коміту публікації й бачить `Published` (див.
        // `DraftVersionLock`). Порядок блокувань — версія першою, як у всіх
        // структурних обробниках.
        var templateId = 0;
        var connections = TemplateConnectionPlan.Empty;
        IReadOnlyList<MixedUnitsDto> mixedUnits = [];
        RecalcIntentRef? intent = null;
        var began = clock.UtcNow;
        await uow.ExecuteInTransactionAsync(
            async token =>
            {
                (templateId, connections, intent, mixedUnits) = await PublishLockedAsync(templateVersionId, userId, reason, token).ConfigureAwait(false);

                // The bindings of the version take effect now, whoever wrote them: the methodologies may reach registries of its tables.
                if (jobs is not null)
                {
                    await RegistryUseTask.QueueAsync(jobs, templateVersionId, inTransaction: true, token).ConfigureAwait(false);
                }
            },
            ct).ConfigureAwait(false);
        await MarkCalculatedMeanwhileAsync(connections, intent, began).ConfigureAwait(false);
        if (jobs is not null)
        {
            await RegistryUseTask.QueueAsync(jobs, templateVersionId, inTransaction: false, ct).ConfigureAwait(false);
        }

        await metadataCache.InvalidateAsync(templateVersionId, ct).ConfigureAwait(false);

        // ⛔ ПІСЛЯ коміту й поза транзакцією: збій вʼюх публікацію не відкочує.
        // ⛔ P-4b (D-479): і НЕ в цьому HTTP-запиті — на реальному шаблоні Land генерація вʼюх займала ~131 с із ~135 с
        // публікації. Фоновою задачею злиття на шаблон; публікація не звітує про вʼюхи, яких не будувала: стан — на
        // картці `reportviews` («оновлюються» → готово або збій), задача — у черзі /admin/jobs (повтор — «Restart»).
        if (jobs is null)
        {
            await GenerateViewsBestEffortAsync(templateVersionId, ct).ConfigureAwait(false);
            return connections.ToDto(mixedUnits);
        }

        await QueueViewsAsync(templateId, templateVersionId, userId, ct).ConfigureAwait(false);
        return connections.ToDto(mixedUnits);
    }

    /// <summary>
    /// ✎ P-4b (D-479): ставить перегенерацію вʼюх шаблону у фон — ЗЛИТТЯМ на шаблон (<see cref="ReportViewsTarget"/>).
    /// </summary>
    /// <remarks>
    /// ⚠ Злиття, а не витіснення (<c>EnqueueExclusiveAsync</c>): автоматична постановка не перериває прогін, що вже йде, —
    /// друга публікація того самого шаблону ставить ще один прогін ПІСЛЯ нього (черга в базі) або зливається з тим, що
    /// чекає. ✎ P-4b P2: версія йде в набір, що чекає (<see cref="IReportViewStatus.Pending(int, int)"/>), і задача забирає
    /// весь набір — злиття не губить жодної, а старих версій задача не перебудовує.
    /// ⚠ Збій ПОСТАНОВКИ не відкочує вже закомічену публікацію: він — на картці <c>reportviews</c> і в журналі;
    /// відновлення — старт застосунку (перегенерує вʼюхи, чиї входи змінилися) або <c>EXEC rpt.usp_GenerateTemplateViews</c>.
    /// </remarks>
    private async Task QueueViewsAsync(int templateId, int templateVersionId, int userId, CancellationToken ct)
    {
        var generation = viewStatus?.Pending(templateId, templateVersionId) ?? 0;
        try
        {
            await jobs!
                .EnqueueCoalescedAsync<IReportViewsJob>(
                    ReportViewsTarget.Of(templateId), new ReportViewsTask(templateId, templateVersionId), ct, userId)
                .ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Найкраще зусилля: збій постановки не має ламати вже закомічену публікацію.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            // Лише власна позначка: новішу (паралельна публікація з поставленою задачею) не знімати.
            // ⛔ SEC (TIER2, F13 #872 delta P2): картку читає анонімний /health/ready — сирий ex.Message туди не йде
            // (ReportViewQueueFailure); повний виняток — у Warning під тією самою кореляцією.
            var correlation = ReportViewQueueFailure.Correlation(currentUser.CorrelationId);
            viewStatus?.Settled(templateId, generation);
            viewStatus?.Failed(ReportViewQueueFailure.Of(
                templateVersionId, ex, "Report view regeneration was not queued.", correlation));
            if (logger is not null)
            {
                LogViewsNotQueued(logger, ex, templateVersionId, correlation);
            }
        }
    }

    /// <summary>Публікація під блоком рядка версії, усередині транзакції; повертає шаблон версії, підключені колонки й намір позначити їхні місяці.</summary>
    private async Task<(int TemplateId, TemplateConnectionPlan Connections, RecalcIntentRef? Intent, IReadOnlyList<MixedUnitsDto> MixedUnits)> PublishLockedAsync(
        int templateVersionId, int userId, string reason, CancellationToken ct)
    {
        // ⚠ Стан, повернений блоком, тут не перевіряється окремо: відмову
        // для вже опублікованої версії дає `version.Publish` нижче тим самим
        // кодом `ECR-TMPL-0409`, і сутність читається вже ПІСЛЯ блоку, тобто
        // несе закомічений стан.
        await versionStore.LockVersionForUpdateAsync(templateVersionId, ct).ConfigureAwait(false);

        // ⛔ Саме `GetWithStructureAsync`, а не `IRepository.GetAsync`. Другий —
        // це `FindAsync` без жодного `Include` при вимкненому лінивому
        // завантаженні, тож `version.Sheets` приходила ПОРОЖНЬОЮ, і все нижче
        // працювало на порожнечі: дванадцять перевірок §12 не бачили жодної
        // формули, `CheckRules` — жодного правила, `Dependencies` — жодної
        // залежності. Версія з незакритою дужкою і посиланням на неіснуючу
        // колонку публікувалася кодом `204`.
        //
        // ⚠ Одинадцять тестів публікації цього не бачили, бо підставляли мок
        // репозиторію, який віддавав граф, зібраний рефлексією в пам'яті: мок
        // відрізнявся від реалізації рівно тим, у чому полягав дефект
        // (`A7 §4.3`).
        //
        // ⚠ `DeprecateAsync` нижче й далі бере версію з репозиторію: їй
        // потрібен лише стан, і вантажити заради нього всю структуру означало
        // б платити за відкат ціною публікації.
        var version = await versionStore.GetWithStructureAsync(templateVersionId, ct).ConfigureAwait(false);

        // Усі дванадцять перевірок із 02b §12 — синтаксис, резолвінг, типи,
        // ациклічність, розкриття діапазонів, сумісність одиниць.
        // ⚠ Обидва контексти передаються ЯВНО: без контексту типів перевірка №3
        // мовчки не виконувалася (Q-072), без контексту одиниць — перевірка
        // сумісності (ФВ-16.6). Значення за замовчуванням тут ховало б пропуск.
        var structure = PublishChecks.Snapshot(version);
        var catalogue = await unitCatalog.GetAsync(ct).ConfigureAwait(false);

        // ✎ hse400-direct-ref P1 (AC-5): невідомий шаблон-джерело, таблиця чи рядок DOCVALUE — відмова публікації.
        var sources = sourceDocuments is not null
                      && version.Sheets.SelectMany(s => s.Tables).SelectMany(t => t.Formulas)
                          .Any(f => !f.IsDeleted && Ecr.Expressions.Evaluation.SourceDocumentForms.MayUse(f.Expression))
            ? new Ecr.Expressions.Binding.SourceTemplateCatalog(
                await sourceDocuments.ListSourceTemplatesAsync(ct).ConfigureAwait(false))
            : null;

        var diagnostics = PublishChecks.Run(
            version,
            formulaEngine,
            new SnapshotTypeContext(structure) { SourceTemplates = sources },
            new SnapshotUnitContext(structure, catalogue));

        // ⛔ Плюс дві перевірки ПРАВИЛ: суперечливі рівні на одній області
        // (`ФВ-5.10`) і обов'язкові колонки, яких не перевіряє ніхто
        // (`ФВ-5.11`). Обидві названі вимогами і не існували: `Run`
        // дивиться лише на формули, тому суперечність між правилами
        // виявлялася в рантаймі — коли оператор уже не може зберегти рядок
        // і не розуміє чому.
        //
        // ⚠ Результати ЗЛИВАЮТЬСЯ в один перелік: публікація або проходить
        // цілком, або відхиляється з усіма проблемами одразу. Окрема
        // відмова на правила означала б два кола виправлень замість одного.
        diagnostics = [.. diagnostics, .. PublishChecks.CheckRules(version)];

        // ⛔ V-03: дві формули в одну комірку — відхиляється тут, до
        // перерахунку, який на такій конфігурації падав на PRIMARY KEY.
        diagnostics = [.. diagnostics, .. FormulaTargetConflicts.Check(version, formulaEngine)];

        // ⛔ V-19: вирази правил валідації публікація досі не розбирала взагалі.
        diagnostics = [.. diagnostics, .. RuleExpressionChecks.Check(version, formulaEngine)];

        // ⛔ Плюс перевірка СТРУКТУРИ: версія без жодного аркуша публікувалася
        // кодом `204`, і ні домен, ні сервер цього не бачили (директива №09
        // §6.5, `S-09`). `TemplateVersion.Publish` навмисно не перевіряє це
        // сама — валідація цілісності відбувається до виклику (ФВ-2.9).
        //
        // ⛔ Прив'язки методологій БЕРУТЬСЯ ТУТ і передаються явно: вони не
        // належать графу версії (`TableDef` не має навігації на
        // `cfg.CalculationBinding`), тож без цього виклику перевірка
        // `ECR-TMPL-4226` вважала б неприв'язаною кожну колонку типу
        // `Calculated` — тобто відхиляла б нормальну конфігурацію.
        var boundColumnIds = await calculationBindings
            .ListBoundColumnIdsAsync(templateVersionId, ct)
            .ConfigureAwait(false);

        // ⛔ FP-5: приймач активного зв'язку Rollup — теж джерело значення колонки `Formula`: його пише
        // `RelationRecalculator`, формули шаблону чи прив'язки в нього бути не може (D-230). Без цього
        // публікація вимагала фіктивну формулу `0`.
        var relations = await versionStore.ListTableRelationsAsync(templateVersionId, ct).ConfigureAwait(false);
        var rollupTargets = PublishChecks.RollupTargetColumnIds(version, relations);
        IReadOnlySet<int> sourcedColumnIds = rollupTargets.Count == 0
            ? boundColumnIds
            : new HashSet<int>(boundColumnIds.Concat(rollupTargets));

        diagnostics = [.. diagnostics, .. PublishChecks.CheckStructure(version, sourcedColumnIds)];

        // F332: saving a relation asks the same, but a copy of a version brings its relations without being saved.
        diagnostics = [.. diagnostics, .. MethodologyResultReads.OfRelations(version, relations)];

        // ⛔ D-R2: активна прив'язка до методології без опублікованої версії валила б
        // ВЕСЬ перерахунок документа — відмовляємо тут, до публікації.
        var unpublishedBindings = await calculationBindings
            .ListBindingsToUnpublishedMethodologiesAsync(templateVersionId, ct)
            .ConfigureAwait(false);

        diagnostics = [.. diagnostics, .. PublishChecks.CheckBindingMethodologiesPublished(unpublishedBindings)];

        // ⛔ P2-1: дві активні прив'язки з однаковим предикатом на одній колонці.
        var activeBindings = await calculationBindings
            .ListActiveBindingsAsync(templateVersionId, ct)
            .ConfigureAwait(false);

        diagnostics = [.. diagnostics, .. PublishChecks.CheckDuplicateColumnBindings(activeBindings)];

        // Card C01: one stored number cannot be right in two columns with different units.
        diagnostics = [.. diagnostics, .. PublishChecks.CheckOutputColumnUnits(activeBindings)];

        // ⛔ D-474: річна розкладка з місячно-залежним розрахунком у немісячній колонці показала б число одного місяця як річне.
        diagnostics = [.. diagnostics, .. PublishChecks.CheckYearLayoutPeriodDependence(version, formulaEngine, activeBindings)];

        // ✎ LAND-YEAR L0a: хибний псевдонім місячного входу мовчки годував би методологію чужим місяцем.
        var monthInputAliases = await versionStore.ListMonthInputAliasesAsync(templateVersionId, ct).ConfigureAwait(false);
        diagnostics = [.. diagnostics, .. PublishChecks.CheckMonthInputAliases(version, monthInputAliases)];

        // F250: a project made with the draft. A project of quarters has no place for a column of one month, whenever the column came.
        if (PublishChecks.LiveTables(version.Sheets).Any(t => t.Columns.Any(c => c is { IsDeleted: false, IsMonthColumn: true })))
        {
            var projects = await versionStore.ListProjectsWithoutMonthsAsync(templateVersionId, ct).ConfigureAwait(false);
            if (projects.Count > 0)
            {
                var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
                var named = projects.FirstOrDefault(p => Projects.ProjectVisibility.IsKnownByRole(profile, p.ProjectId));
                diagnostics = [.. diagnostics, PublishChecks.ProjectWithoutMonths(named?.Code)];
            }
        }

        // ✎ RC16-2: ціль Lookup-колонок і Lookup-полів шапки - живий активний довідник.
        // Без сховища довідників (збирання без нього) існування цілі не перевіряється, як і в `PublishMethodologyHandler`;
        // Lookup без довідника (R16-1) відсівається завжди.
        HashSet<int>? usable = null;
        if (registries is not null)
        {
            usable = [];
            foreach (var registryId in PublishChecks.LookupRegistryIds(version))
            {
                var definition = await registries.FindDefinitionByIdAsync(registryId, ct).ConfigureAwait(false);
                if (definition is { IsActive: true })
                {
                    usable.Add(registryId);
                }
            }
        }

        diagnostics = [.. diagnostics, .. PublishChecks.CheckLookupRegistries(version, usable)];

        // ✎ P4: клон старої версії з живою формулою на остаточно видалений довідник — відмова, а не тихий #REF у документах.
        // ✎ no-hardcode PR11: будь-який довідник, названий живою формулою чи правилом і відсутній у даних (не перелік кодів у коді).
        if (registries is not null)
        {
            foreach (var code in PublishChecks.MentionedRegistryCodes(version, formulaEngine).Order(StringComparer.OrdinalIgnoreCase))
            {
                if (await registries.FindDefinitionAsync(code, ct).ConfigureAwait(false) is null)
                {
                    diagnostics = [.. diagnostics, .. PublishChecks.FindRegistryMentions(version, code)];
                }
            }
        }

        // F164: no document has a value for an attribute that the registry does not have.
        if (registries is not null && TemplateRegistryUses.MayReadFields(version))
        {
            var definitions = await registries.ListDefinitionsAsync(ct).ConfigureAwait(false) ?? [];
            var missing = FormulaAttributeCheck.Run(version, formulaEngine, definitions);
            if (missing.Count > 0)
            {
                var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
                missing = FormulaAttributeCheck.ToldTo(
                    missing,
                    code => definitions.Any(d => string.Equals(d.Code, code, StringComparison.OrdinalIgnoreCase)
                                                 && Registries.RegistryAccess.CanAccess(profile, "Registry.View", GrantLevel.Read, d.Id)));
            }

            diagnostics = [.. diagnostics, .. missing];
        }

        // ✎ R-3 (рішення PO 11.11, D-478): код колонки не міняє родину типу між опублікованими версіями шаблону -
        // інакше стабільна вʼюха SSRS (rpt.usp_GenerateStableViews) зробила б її nvarchar. Один запит, у транзакції
        // публікації (під блоком версії).
        var publishedColumns = await versionStore
            .ListPublishedColumnTypesAsync(version.TemplateId, ct)
            .ConfigureAwait(false);
        diagnostics = [.. diagnostics, .. PublishChecks.CheckColumnTypeFamilies(version, publishedColumns)];

        // integ-source-doc-reader-generic: a calculated row that no short formula name fills would stay empty without a word.
        // The published version is read only when there is such a row (rare).
        var notAddressed = PublishChecks.FindNotAddressedRows(version);
        if (notAddressed.Count > 0)
        {
            var current = await versionStore.FindPublishedVersionIdAsync(version.TemplateId, ct).ConfigureAwait(false);
            var before = current is { } id
                ? PublishChecks.FindNotAddressedRows(await versionStore.GetWithStructureAsync(id, ct).ConfigureAwait(false))
                : [];
            diagnostics = [.. diagnostics, .. PublishChecks.CheckNotAddressedRows(notAddressed, before)];
        }

        // PRMG: форми REG* над колонкою, що має ціллю групу типів дозволів, не підтримуються (v1). Публікація - рідка дія,
        // тож `EnsureFreshAsync` (≤ 1 запит на 5 с) тут не на гарячому шляху.
        // ⚠ ПОРЯДОК ВОРІТ: ця перевірка мовчки пропускає нерозібраний вираз - його відхиляють `PublishChecks.Run` і
        // `RuleExpressionChecks.Check` вище. Не переставляти її перед ними (сторож порядку -
        // `PermitGroupGuardTests.Ворота_публікації_розбирають_вирази_раніше_за_перевірку_груп`).
        if (permitGroups is not null)
        {
            var lookupTargets = PublishChecks.LookupRegistryIds(version);
            if (lookupTargets.Count > 0)
            {
                await permitGroups.EnsureFreshAsync(ct).ConfigureAwait(false);
                var groupTargets = lookupTargets.Where(permitGroups.IsGroup).ToHashSet();
                diagnostics = [.. diagnostics, .. PublishChecks.CheckGroupLookupFormulas(version, groupTargets, formulaEngine)];
            }
        }

        // RC14 (Land): конфлікт, де вибір методології робиться правилами, не блокує — лише журнал.
        if (logger is not null)
        {
            foreach (var conflict in PublishChecks.FindRuleSelectedColumnConflicts(activeBindings))
            {
                LogRuleSelectedBindingConflict(logger, templateVersionId, conflict);
            }

            // D-474: місячні колонки без групи заголовків — попередження, не відмова (смугу додають і після публікації).
            foreach (var bare in PublishChecks.FindMonthColumnsWithoutMonthGroup(version))
            {
                LogMonthColumnsWithoutGroup(logger, templateVersionId, bare);
            }
        }

        if (diagnostics.Count > 0)
        {
            // Усі проблеми одразу, а не перша: інакше користувач публікував би
            // версію десятки разів, виправляючи по одній.
            //
            // ⛔ V-19: відмова несе КОНКРЕТНУ причину з ключем (ключ першого
            // зауваження, що його має, з підстановками), а не лише загальне
            // «does not pass validation» — причина раніше лежала тільки в
            // `diagnostics` українським реченням.
            throw ExpressionRejection.Build(
                diagnostics,
                "err.ECR-TMPL-0422.publishRejected",
                $"Публікацію відхилено: знайдено проблем — {diagnostics.Count}.");
        }

        // ⛔ Граф залежностей фіксується САМЕ ТУТ і зберігається. Діапазони
        // при цьому вже розкриті в конкретні рядки: у рантаймі діапазонів не
        // існує (`B03` §4).
        //
        // До цього таблиця `cfg.FormulaDependency` не наповнювалася нічим, і
        // наслідок був найтихішим із можливих: граф порожній, каскадний
        // перерахунок не бачить похідних комірок, числа лишаються старими —
        // без жодної помилки на екрані (`A7-63`).
        var dependencies = PublishChecks.Dependencies(version, formulaEngine);

        // ✎ hse400-direct-ref P2: збереження ставить шаблон-джерело ребрам DOCVALUE (код → id), тож — ДО перевірки циклу
        // (вона бачить ребро «джерело → шаблон»). Відмова нижче відкочує транзакцію публікації разом із ним.
        await versionStore
            .ReplaceFormulaDependenciesAsync(templateVersionId, dependencies, ct)
            .ConfigureAwait(false);

        // A retired registry field: a quick refusal before the checks below; the lock is taken right before the publication.
        await RefuseRetiredFieldsAsync(version, hold: false, ct).ConfigureAwait(false);

        // fx-registry-use-complete: without these rows a changed registry marks no document of this version as out of date.
        if (registryUses is not null && registries is not null)
        {
            var uses = TemplateRegistryUses.CanExist(version, dependencies)
                ? TemplateRegistryUses.Of(
                    version, dependencies, formulaEngine, await registries.ListDefinitionsAsync(ct).ConfigureAwait(false) ?? [])
                : [];
            await registryUses.ReplaceTemplateUsesAsync(templateVersionId, uses, ct).ConfigureAwait(false);
        }

        // ✎ B179 L3 (дизайн §4): версія, що замкнула б цикл «шаблон → довідник → … → той самий шаблон», не публікується.
        await DependencyCyclePublishCheck.RefuseAsync(dependencyGraph, version, dependencies, ct).ConfigureAwait(false);

        // ✎ D-603: прив'язки комірок до PI, заведені чи зняті на версії-джерелі після клону, доводяться до чернетки
        // в тій самій транзакції — інакше документи, перенесені на нову версію, губили б нові прив'язки (чи писали б зняті).
        await versionStore.ReconcileCellBindingsAsync(templateVersionId, userId, clock.UtcNow, ct).ConfigureAwait(false);

        // fx-publish-connects-columns: after every check, so a refused version connects nothing; in the same transaction, so a
        // published version is never seen without its bindings.
        var connections = TemplateConnectionPlan.Empty;
        if (connector is not null)
        {
            // publish-both-at-once: from here to the commit no methodology is published. As late as possible: the checks above take seconds.
            if (order is not null)
            {
                await order.EnterTemplateAsync(ct).ConfigureAwait(false);
            }

            connections = await connector.PlanAsync(templateVersionId, ct).ConfigureAwait(false);
            connector.Add(connections);
        }

        // Перехід стану. Кидає ECR-TMPL-0409, якщо версія вже опублікована;
        // виняток виходить назовні до SaveChanges, тому часткових змін немає.
        // The same lock as a retirement of a field, so the two take turns (RetiredFieldGuard). After every other lock and check.
        await RefuseRetiredFieldsAsync(version, hold: true, ct).ConfigureAwait(false);

        version.Publish(userId, clock.UtcNow);

        // Аудит і зміна стану — в одній транзакції: подія публікації без
        // публікації (і навпаки) зробила б журнал недостовірним.
        // ⛔ C4: коментар тут стояв і раніше, а транзакції не було — `INSERT`
        // аудиту автокомітився до `SaveChangesAsync`. ⛔ C5: транзакція тепер
        // охоплює й блок, і читання знімка, і перевірки (див. `PublishAsync`).
        await audit.WritePublicationEventAsync(
            new PublicationEventRecord(
                clock.UtcNow, EntityType: "TemplateVersion", EntityId: templateVersionId,
                ResultDiffJson: connections.ToJournal(), ChangeReason: reason, ChangedByUserId: userId),
            ct).ConfigureAwait(false);

        await uow.SaveChangesAsync(ct).ConfigureAwait(false);
        var intent = connector is null ? null : await connector.QueueAsync(connections, ct).ConfigureAwait(false);

        return (version.TemplateId, connections, intent, MixedUnitFormulas.Find(version, formulaEngine, catalogue));
    }

    /// <summary>
    /// Вʼюхи сирих даних для SSRS (ФВ-10.2, ФВ-10.4) — ПІСЛЯ коміту публікації,
    /// «найкращим зусиллям».
    /// </summary>
    /// <remarks>
    /// ⛔ Рішення координатора 2026-09-30: SSRS-шар другорядний, публікація — ядро.
    /// Раніше виклик ішов у тій самій транзакції, і таблиця &gt; 250 колонок
    /// (50422) чи зіткнення імен (50409) відкочували публікацію. Тепер збій —
    /// Warning із причиною (вона несе шаблон, версію, аркуш і таблицю) і картка
    /// <c>reportviews</c> на <c>/health/ready</c> (Degraded); повтор — на старті й
    /// <c>EXEC rpt.usp_GenerateTemplateViews</c> (runbook). DDL робить процедура (D-66).
    /// </remarks>
    private async Task GenerateViewsBestEffortAsync(int templateVersionId, CancellationToken ct)
    {
        try
        {
            await reportViews.GenerateAsync(templateVersionId, ct).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Найкраще зусилля: будь-який збій вʼюх не має ламати вже закомічену публікацію.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            var code = viewStatus?.Snapshot().FirstOrDefault(f => f.TemplateVersionId == templateVersionId)?.Code;
            if (logger is not null)
            {
                LogViewsFailed(logger, templateVersionId, code, ex.Message);
            }
        }
    }

    /// <summary>After the commit, so never thrown and never cancelled: the version is published.</summary>
    private async Task MarkCalculatedMeanwhileAsync(TemplateConnectionPlan connections, RecalcIntentRef? intent, DateTime began)
    {
        if (connector is null)
        {
            return;
        }

        try
        {
            await connector.MarkCalculatedMeanwhileAsync(connections, intent, began, clock.UtcNow, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (logger is not null)
            {
                LogMeanwhileNotMarked(logger, ex, connections.TemplateVersionId);
            }
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Template version {TemplateVersionId} is published, but the months that were being calculated meanwhile are not marked as out of date. "
            + "Their new result columns may be empty: recalculate the months whose calculation went on during the publication.")]
    private static partial void LogMeanwhileNotMarked(ILogger logger, Exception exception, int templateVersionId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Публікація версії {TemplateVersionId} збережена, але вʼюхи rpt.v_* не створено (код {Code}): {Reason}. "
            + "SSRS не бачить цієї версії, доки причину не усунуто; повтор — старт застосунку чи EXEC rpt.usp_GenerateTemplateViews.")]
    private static partial void LogViewsFailed(ILogger logger, int templateVersionId, int? code, string reason);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Публікація версії {TemplateVersionId} збережена, але перегенерацію вʼюх rpt.v_* не поставлено; кореляція {CorrelationId}. "
            + "Повтор — старт застосунку чи EXEC rpt.usp_GenerateTemplateViews.")]
    private static partial void LogViewsNotQueued(ILogger logger, Exception exception, int templateVersionId, string correlationId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Версія шаблону {TemplateVersionId}: кілька активних прив'язок на одну колонку з однаковим предикатом "
            + "({Conflict}); вибір методології робиться правилами (MethodologyRule/CategoryRule) — публікацію не заблоковано.")]
    private static partial void LogRuleSelectedBindingConflict(ILogger logger, int templateVersionId, string conflict);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Версія шаблону {TemplateVersionId}: місячні колонки без групи заголовків ({Detail}) — у сітці не видно, "
            + "до якого місяця належить колонка; публікацію не заблоковано (група — презентаційне поле, tools/land/Add-LandMonthGroups.ps1).")]
    private static partial void LogMonthColumnsWithoutGroup(ILogger logger, int templateVersionId, string detail);

    /// <summary>
    /// Виводить версію з обігу — відкат без видалення (<c>ФВ-7.8</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Версія **не видаляється**: на неї посилаються проєкти, подані форми,
    /// зрізи звітності й аудит структурних змін. Зміст відкату — «більше не
    /// брати в нові проєкти», а не «стерти сліди».
    ///
    /// ⛔ Право те саме, що на публікацію: вивести з обігу — рішення тієї
    /// самої ваги, що й випустити. Окреме право тут означало б, що відкат
    /// може зробити той, кому не довірили публікацію.
    ///
    /// ⚠ Проєкти, прив'язані до цієї версії, працюють далі (<c>ФВ-1.2</c>):
    /// інакше відкат зупинив би заповнення форм посеред періоду.
    /// </remarks>
    /// <param name="templateVersionId">Версія.</param>
    /// <param name="userId">Хто виводить з обігу.</param>
    /// <param name="reason">Причина; потрапляє в журнал публікацій.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task DeprecateAsync(
        int templateVersionId, int userId, string reason, CancellationToken ct)
    {
        await ListTemplatesHandler
            .RequireAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);

        var version = await versions.GetAsync(templateVersionId, ct).ConfigureAwait(false);

        version.Deprecate(userId, clock.UtcNow);

        // ⛔ C4: подія й зміна стану — одним комітом.
        await uow.ExecuteInTransactionAsync(
            async token =>
            {
                await audit.WritePublicationEventAsync(
                    new PublicationEventRecord(
                        clock.UtcNow, EntityType: "TemplateVersion", EntityId: templateVersionId,
                        ResultDiffJson: null, ChangeReason: reason, ChangedByUserId: userId),
                    token).ConfigureAwait(false);

                await uow.SaveChangesAsync(token).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        // Ключ кешу не змінився — змінився СТАН версії, а структура ні. Але
        // знімок несе і статус, і саме за ним конфігуратор вирішує, чи
        // пропонувати версію в нових проєктах.
        await metadataCache.InvalidateAsync(templateVersionId, ct).ConfigureAwait(false);
    }

    /// <summary>Refuses a version that reads a retired registry field; <paramref name="hold"/> - with the lock of the rows.</summary>
    private async Task RefuseRetiredFieldsAsync(TemplateVersion version, bool hold, CancellationToken ct)
    {
        // A binding of a permit table reads its fields too: a renewed permit takes the cells of the sheet from them.
        var bound = fieldReaders is null
            ? []
            : await fieldReaders.ListPermitBindingReadsAsync(version.Id, ct).ConfigureAwait(false) ?? [];
        if (registries is null || (bound.Count == 0 && !TemplateRegistryUses.MayReadFields(version)))
        {
            return;
        }

        await Registries.Retirement.RetiredFieldGuard.RefuseAsync(
            registries,
            shapes =>
            [
                .. TemplateRegistryUses.FieldReadsOfVersion(version, formulaEngine, shapes),
                .. bound.Select(b => (b.Reader, (IReadOnlyList<RegistryFieldRead>)[new RegistryFieldRead(b.RegistryCode, [b.FieldCode])])),
            ],
            access,
            currentUser.UserId,
            ct,
            hold: hold).ConfigureAwait(false);
    }
}

/// <summary>Проблема публікації у відповіді API.</summary>
/// <remarks>
/// Окремий тип, а не <c>ExpressionDiagnostic</c>: у відповідь іде рівно те, що
/// потрібно конфігуратору для підсвічування — код, текст і межі фрагмента.
/// </remarks>
/// <param name="Code">Код помилки з каталогу.</param>
/// <param name="Message">
/// Пояснення англійською — запасний варіант, коли <paramref
/// name="MessageKey"/> відсутній (діагностики публікації — `TypeChecker`,
/// `UnitChecker` і сусіди — його поки не несуть, `Q-303` навмисно обмежена
/// синтаксисом парсера/лексера) або клієнт не може його розв'язати.
/// </param>
/// <param name="Position">Зсув у тексті виразу.</param>
/// <param name="Length">Довжина проблемного фрагмента.</param>
/// <param name="MessageKey">
/// Ключ каталогу рядків для локалізації клієнтом (`Q-303`); <c>null</c> —
/// клієнт показує <paramref name="Message"/> як є.
/// </param>
/// <param name="MessageParams">Підстановки для <paramref name="MessageKey"/>.</param>
public sealed record DiagnosticInfo(
    string Code,
    string Message,
    int Position,
    int Length,
    string? MessageKey = null,
    IReadOnlyDictionary<string, string>? MessageParams = null);
