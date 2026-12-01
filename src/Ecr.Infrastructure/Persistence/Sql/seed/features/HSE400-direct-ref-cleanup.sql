-- HSE400:direct-ref-cleanup ── ru/kz P4: джерело прямого посилання замість зв'язки й довідника складу; власна порція ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'dependencyGraph.source', N'ru', N'Источник прямых ссылок'),
    (N'dependencyGraph.source', N'kz', N'Тікелей сілтемелер дереккөзі'),
    (N'dependencyGraph.source.noConsumers', N'ru', N'Потребителей нет.'),
    (N'dependencyGraph.source.noConsumers', N'kz', N'Тұтынушылар жоқ.'),
    (N'dependencyGraph.source.consumers', N'ru', N'Потребители: {consumers}'),
    (N'dependencyGraph.source.consumers', N'kz', N'Тұтынушылар: {consumers}'),
    (N'registries.deletion.reported', N'ru', N'Не блокируют: ссылки из неактуальных версий показаны и будут удалены вместе со справочником:'),
    (N'registries.deletion.reported', N'kz', N'Бөгет емес: ескірген нұсқалардағы сілтемелер көрсетіледі және анықтамалықпен бірге жойылады:')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- HSE400:direct-ref-cleanup ── кінець секції ──

-- HSE400:direct-ref-cleanup ── en: нові ключі; ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'dependencyGraph.source', N'en', N'Source of direct references', 1),
    (N'dependencyGraph.source.noConsumers', N'en', N'No consumers.', 1),
    (N'dependencyGraph.source.consumers', N'en', N'Consumers: {consumers}', 1),
    (N'registries.deletion.reported', N'en', N'Not blocking: references from non-live versions are shown and will be removed with the registry:', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- HSE400:direct-ref-cleanup ── кінець секції ──

-- HSE400:direct-ref-cleanup ── змінені тексти наявних ключів (нові значення вже в базових порціях B179:dependency-graph) ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'err.ECR-REQ-0422.sourceFlagsInvalid', N'en', N'Give at least one link switch: "read from document" or "recalculate dependents".', N'Specify the "recalculate dependents" switch (true or false).'),
    (N'err.ECR-REQ-0422.sourceFlagsInvalid', N'ru', N'Укажите хотя бы один переключатель связи: «читать из документа» или «пересчитывать зависимые».', N'Укажите переключатель «пересчитывать зависимые» (да или нет).'),
    (N'err.ECR-REQ-0422.sourceFlagsInvalid', N'kz', N'Байланыстың кемінде бір ауыстырғышын көрсетіңіз: «құжаттан оқу» немесе «тәуелділерді қайта есептеу».', N'«Тәуелділерді қайта есептеу» ауыстырғышын көрсетіңіз (иә немесе жоқ).'),
    (N'err.ECR-CALC-0404.sourceBinding', N'en', N'The document source binding was not found.', N'The document source was not found.'),
    (N'err.ECR-CALC-0404.sourceBinding', N'ru', N'Связь документа-источника не найдена.', N'Источник документа не найден.'),
    (N'err.ECR-CALC-0404.sourceBinding', N'kz', N'Дереккөз құжатының байланысы табылмады.', N'Құжат дереккөзі табылмады.'),
    (N'dependencyGraph.reads.from', N'en', N'{source} → registry {registry}', N'Reads document {source} directly'),
    (N'dependencyGraph.reads.from', N'ru', N'{source} → справочник {registry}', N'Читает документ {source} напрямую'),
    (N'dependencyGraph.reads.from', N'kz', N'{source} → {registry} анықтамалығы', N'{source} құжатын тікелей оқиды'),
    (N'dependencyGraph.state.label', N'en', N'Source gate for link {code}', N'Source gate for {code}'),
    (N'dependencyGraph.state.label', N'ru', N'Допуск источника для связи {code}', N'Допуск источника {code}'),
    (N'dependencyGraph.state.label', N'kz', N'{code} байланысы үшін дереккөзге рұқсат', N'{code} дереккөзіне рұқсат'),
    (N'dependencyGraph.confirm.title', N'en', N'Change link {code}?', N'Change source {code}?'),
    (N'dependencyGraph.confirm.title', N'ru', N'Изменить связь {code}?', N'Изменить источник {code}?'),
    (N'dependencyGraph.confirm.title', N'kz', N'{code} байланысын өзгерту керек пе?', N'{code} дереккөзін өзгерту керек пе?'),
    (N'dependencyGraph.confirm.verb', N'en', N'Change link', N'Change source'),
    (N'dependencyGraph.confirm.verb', N'ru', N'Изменить связь', N'Изменить источник'),
    (N'dependencyGraph.confirm.verb', N'kz', N'Байланысты өзгерту', N'Дереккөзді өзгерту'),
    (N'dependencyGraph.saved', N'en', N'Link changed.', N'Source changed.'),
    (N'dependencyGraph.saved', N'ru', N'Связь изменена.', N'Источник изменён.'),
    (N'dependencyGraph.saved', N'kz', N'Байланыс өзгертілді.', N'Дереккөз өзгертілді.'),
    (N'nav.dependencyGraph.description', N'en', N'Which documents read the data of which source documents, in what order they are calculated, and what proves it. The source link switches are here too.', N'Which documents read the data of which source documents, in what order they are calculated, and what proves it. The source gate and recalculation switches are here too.'),
    (N'nav.dependencyGraph.description', N'ru', N'Какие документы читают данные каких документов-источников, в каком порядке они считаются и чем это доказано. Здесь же переключатели связей источников.', N'Какие документы читают данные каких документов-источников, в каком порядке они считаются и чем это доказано. Здесь же переключатели допуска источников и пересчёта зависимых.'),
    (N'nav.dependencyGraph.description', N'kz', N'Қандай құжаттар қандай дереккөз құжаттардың деректерін оқиды, олар қандай ретпен есептеледі және бұл немен дәлелденген. Мұнда дереккөз байланыстарының ауыстырғыштары да бар.', N'Қандай құжаттар қандай дереккөз құжаттардың деректерін оқиды, олар қандай ретпен есептеледі және бұл немен дәлелденген. Мұнда дереккөздерге рұқсат пен тәуелдіні қайта есептеу ауыстырғыштары да бар.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- HSE400:direct-ref-cleanup ── кінець секції ──

-- HSE400:direct-ref-cleanup ── прибрані ключі (довідник складу, прапор складу, зв'язка джерела, перемикач «читати з документа»); останні значення ──
INSERT INTO #UiRemoved ([Key], Lang, OldVal)
SELECT v.[Key], v.Lang, v.OldVal
  FROM (VALUES
    (N'dependencyGraph.fills', N'ru', N'Наполняет справочники'),
    (N'dependencyGraph.fills', N'kz', N'Анықтамалықтарды толтырады'),
    (N'dependencyGraph.fills.registry', N'ru', N'Справочник {registry}'),
    (N'dependencyGraph.fills.registry', N'kz', N'{registry} анықтамалығы'),
    (N'dependencyGraph.fills.noConsumers', N'ru', N'Потребителей нет.'),
    (N'dependencyGraph.fills.noConsumers', N'kz', N'Тұтынушылар жоқ.'),
    (N'dependencyGraph.fills.consumers', N'ru', N'Потребители: {consumers}'),
    (N'dependencyGraph.fills.consumers', N'kz', N'Тұтынушылар: {consumers}'),
    (N'dependencyGraph.flag.readFromDocument', N'ru', N'Читать состав из документа'),
    (N'dependencyGraph.flag.readFromDocument', N'kz', N'Құрамды құжаттан оқу'),
    (N'dependencyGraph.flag.readFromDocument.hint', N'ru', N'Выключено — потребители читают строки справочника, а не документ-источник.'),
    (N'dependencyGraph.flag.readFromDocument.hint', N'kz', N'Өшірулі — тұтынушылар дереккөз құжатын емес, анықтамалық жолдарын оқиды.'),
    (N'dependencyGraph.confirm.readOn', N'ru', N'Потребители начнут читать состав из документа-источника; зависимые документы пересчитаются.'),
    (N'dependencyGraph.confirm.readOn', N'kz', N'Тұтынушылар құрамды дереккөз құжатынан оқи бастайды; тәуелді құжаттар қайта есептеледі.'),
    (N'dependencyGraph.confirm.readOff', N'ru', N'Потребители вернутся к строкам справочника, документ-источник перестанет учитываться; зависимые документы пересчитаются.'),
    (N'dependencyGraph.confirm.readOff', N'kz', N'Тұтынушылар анықтамалық жолдарына қайтады, дереккөз құжаты ескерілмейді; тәуелді құжаттар қайта есептеледі.'),
    (N'dependencyGraph.fills', N'en', N'Fills registries'),
    (N'dependencyGraph.fills.registry', N'en', N'Registry {registry}'),
    (N'dependencyGraph.fills.noConsumers', N'en', N'No consumers.'),
    (N'dependencyGraph.fills.consumers', N'en', N'Consumers: {consumers}'),
    (N'dependencyGraph.flag.readFromDocument', N'en', N'Read the composition from the document'),
    (N'dependencyGraph.flag.readFromDocument.hint', N'en', N'Off — consumers read the registry rows, not the source document.'),
    (N'dependencyGraph.confirm.readOn', N'en', N'Consumers will start reading the composition from the source document; dependent documents will be recalculated.'),
    (N'dependencyGraph.confirm.readOff', N'en', N'Consumers will return to the registry rows and the source document stops counting; dependent documents will be recalculated.'),
    (N'registries.deletion.kind.sourceBinding', N'en', N'Source document binding'),
    (N'registries.deletion.kind.sourceBinding', N'ru', N'Связь документа-источника'),
    (N'registries.deletion.kind.sourceBinding', N'kz', N'Дереккөз құжатының байланысы'),
    (N'health.facts.hse400Composition', N'ru', N'Land: состав газа из документа HSE400'),
    (N'health.facts.hse400Composition', N'kz', N'Land: газ құрамы HSE400 құжатынан'),
    (N'health.facts.hse400Composition.on', N'ru', N'Включено'),
    (N'health.facts.hse400Composition.on', N'kz', N'Қосулы'),
    (N'health.facts.hse400Composition.off', N'ru', N'Выключено'),
    (N'health.facts.hse400Composition.off', N'kz', N'Өшірулі'),
    (N'health.hse400CompositionOff.title', N'ru', N'Land читает состав газа из справочника, а не из документа HSE400'),
    (N'health.hse400CompositionOff.title', N'kz', N'Land газ құрамын HSE400 құжатынан емес, анықтамалықтан оқиды'),
    (N'health.facts.hse400Composition', N'en', N'Land: HSE400 gas composition from document'),
    (N'health.facts.hse400Composition.on', N'en', N'On'),
    (N'health.facts.hse400Composition.off', N'en', N'Off'),
    (N'health.hse400CompositionOff.title', N'en', N'Land reads the gas composition from the registry, not from the HSE400 document'),
    (N'health.hse400CompositionOff.text', N'en', N'Reading the gas composition from the document is off: the ReadFromDocument bit of the HSE400 → Land source binding (HSE400_LAND_COMPOSITION) is 0, or the binding does not exist yet, while a published HSE400 template and an HSE400 document for the current year exist. Set ReadFromDocument = 1 on the binding (DBA, table cfg.DocumentSourceBinding): it takes effect without a restart. A missing binding is created on the next service start.'),
    (N'health.hse400CompositionOff.text', N'ru', N'Чтение состава газа из документа выключено: бит ReadFromDocument связи источника HSE400 → Land (HSE400_LAND_COMPOSITION) равен 0 или связи ещё нет, а опубликованный шаблон HSE400 и документ HSE400 за текущий год существуют. Установите ReadFromDocument = 1 в связи (DBA, таблица cfg.DocumentSourceBinding): действует без перезапуска. Отсутствующая связь создаётся при следующем запуске службы.'),
    (N'health.hse400CompositionOff.text', N'kz', N'Газ құрамын құжаттан оқу өшірулі: HSE400 → Land дереккөз байланысының (HSE400_LAND_COMPOSITION) ReadFromDocument биті 0-ге тең немесе байланыс әлі жоқ, ал жарияланған HSE400 үлгісі мен ағымдағы жылдың HSE400 құжаты бар. Байланыста ReadFromDocument = 1 орнатыңыз (DBA, cfg.DocumentSourceBinding кестесі): қызметті қайта іске қосу қажет емес. Жоқ байланыс қызмет келесі рет іске қосылғанда жасалады.')
       ) AS v ([Key], Lang, OldVal)
OPTION (RECOMPILE);
GO
-- HSE400:direct-ref-cleanup ── кінець секції ──