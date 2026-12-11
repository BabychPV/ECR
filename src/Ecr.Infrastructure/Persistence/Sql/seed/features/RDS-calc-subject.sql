-- RDS:calc-subject ── en: джерело звітного набору «Зовнішній розрахунок» (integ-calc-pi-3); ru/kz — порцією нижче ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'reportDatasets.shape.calcSubject',         N'en', N'External calculation', 1),
    (N'reportDatasets.pick.calcSubject',          N'en', N'Calculation stream', 1),
    (N'reportDatasets.pick.calcSubjectHint',      N'en', N'The source reads the stream view: input rows, methodology results and the permit of the row.', 1),
    (N'reportDatasets.pick.calcSubjectInactive',  N'en', N'{name} (switched off)', 1),
    (N'reportDatasets.pick.calcSubjectNone',      N'en', N'There are no calculation streams yet.', 1),
    (N'reportDatasets.sources.calcSubjectTitle',  N'en', N'Calculation stream {code}', 1),
    (N'reportDatasets.create.calcViewMissing',    N'en', N'View {view} of the calculation stream does not exist. Generate the calculation stream views first.', 1),
    (N'rds.check.calcSubjectSource',              N'en', N'An external calculation source needs a calculation stream and no template, sheet or table.', 1),
    (N'rds.check.calcSubjectUnknown',             N'en', N'Calculation stream {subject} does not exist.', 1),
    (N'rds.check.calcSubjectInactive',            N'en', N'Calculation stream {subject} is switched off.', 1),
    (N'rds.check.calcSubjectVersions',            N'en', N'A calculation stream has no template versions: clear the version list.', 1),
    (N'rds.check.calcSubjectViewMissing',         N'en', N'View {view} of calculation stream {subject} does not exist. Generate the stream views first.', 1),
    (N'rds.check.calcSubjectJoin',                N'en', N'Join {join}: a calculation stream has no template document and takes the permit of the row (_PermitId). Join a permit or a registry, without "permit valid at the end of the month".', 1),
    (N'rds.check.calcSubjectService',             N'en', N'A calculation stream has only the period: the service value {service} is not available.', 1),
    (N'rds.coverage.calcSubjectUnknown',          N'en', N'Calculation stream {subject} does not exist: the dataset gets no rows from it.', 1),
    (N'rds.coverage.calcSubjectInactive',         N'en', N'Calculation stream {subject} is switched off: its rows are no longer refreshed.', 1),
    (N'rds.coverage.calcColumnGone',              N'en', N'Column {column} is not among the view columns of calculation stream {subject}: it comes empty.', 1),
    (N'piflow.chainCalcBranch',                   N'en', N'Source {ordinal}: calculation stream {code}', 1),
    (N'piflow.chainCalcColumn',                   N'en', N'Stream view column {column}', 1),
    (N'piflow.chainCalcColumnFrom',               N'en', N'{kind}: {source}', 1),
    (N'piflow.chainCalcMethodology',              N'en', N'Methodology of the stream: {methodology}', 1),
    (N'piflow.chainCalcMissing',                  N'en', N'The calculation stream does not exist.', 1),
    (N'piflow.chainCalcInactive',                 N'en', N'The calculation stream is switched off.', 1),
    (N'piflow.chainCalcKind.Input',               N'en', N'Input', 1),
    (N'piflow.chainCalcKind.Output',              N'en', N'Methodology result', 1),
    (N'piflow.chainCalcKind.Permit',              N'en', N'Permit', 1),
    (N'piflow.chainCalcKind.Service',             N'en', N'Service', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- RDS:calc-subject ── кінець секції ──
-- RDS:calc-subject ── ru/kz: ті самі ключі; en — порцією вище ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'reportDatasets.shape.calcSubject',         N'ru', N'Внешний расчёт'),
    (N'reportDatasets.shape.calcSubject',         N'kz', N'Сыртқы есеп'),
    (N'reportDatasets.pick.calcSubject',          N'ru', N'Поток расчёта'),
    (N'reportDatasets.pick.calcSubject',          N'kz', N'Есептеу ағыны'),
    (N'reportDatasets.pick.calcSubjectHint',      N'ru', N'Источник читает вью потока: входные строки, результаты методологии и разрешение строки.'),
    (N'reportDatasets.pick.calcSubjectHint',      N'kz', N'Дереккөз ағынның көрінісін оқиды: кіріс жолдары, әдістеме нәтижелері және жолдың рұқсаты.'),
    (N'reportDatasets.pick.calcSubjectInactive',  N'ru', N'{name} (отключён)'),
    (N'reportDatasets.pick.calcSubjectInactive',  N'kz', N'{name} (өшірілген)'),
    (N'reportDatasets.pick.calcSubjectNone',      N'ru', N'Потоков расчёта пока нет.'),
    (N'reportDatasets.pick.calcSubjectNone',      N'kz', N'Әзірге есептеу ағындары жоқ.'),
    (N'reportDatasets.sources.calcSubjectTitle',  N'ru', N'Поток расчёта {code}'),
    (N'reportDatasets.sources.calcSubjectTitle',  N'kz', N'{code} есептеу ағыны'),
    (N'reportDatasets.create.calcViewMissing',    N'ru', N'Вью {view} потока расчёта нет. Сначала сформируйте вью потоков расчёта.'),
    (N'reportDatasets.create.calcViewMissing',    N'kz', N'Есептеу ағынының {view} көрінісі жоқ. Алдымен есептеу ағындарының көріністерін құрыңыз.'),
    (N'rds.check.calcSubjectSource',              N'ru', N'Источнику «внешний расчёт» нужен поток расчёта, без шаблона, листа и таблицы.'),
    (N'rds.check.calcSubjectSource',              N'kz', N'«Сыртқы есеп» дереккөзіне үлгісіз, парақсыз және кестесіз есептеу ағыны қажет.'),
    (N'rds.check.calcSubjectUnknown',             N'ru', N'Потока расчёта {subject} нет.'),
    (N'rds.check.calcSubjectUnknown',             N'kz', N'{subject} есептеу ағыны жоқ.'),
    (N'rds.check.calcSubjectInactive',            N'ru', N'Поток расчёта {subject} отключён.'),
    (N'rds.check.calcSubjectInactive',            N'kz', N'{subject} есептеу ағыны өшірілген.'),
    (N'rds.check.calcSubjectVersions',            N'ru', N'У потока расчёта нет версий шаблона: очистите список версий.'),
    (N'rds.check.calcSubjectVersions',            N'kz', N'Есептеу ағынында үлгі нұсқалары жоқ: нұсқалар тізімін тазалаңыз.'),
    (N'rds.check.calcSubjectViewMissing',         N'ru', N'Вью {view} потока расчёта {subject} нет. Сначала сформируйте вью потоков.'),
    (N'rds.check.calcSubjectViewMissing',         N'kz', N'{subject} есептеу ағынының {view} көрінісі жоқ. Алдымен ағын көріністерін құрыңыз.'),
    (N'rds.check.calcSubjectJoin',                N'ru', N'Присоединение {join}: у потока расчёта нет документа шаблона, разрешение он берёт из строки (_PermitId). Присоединяйте разрешение или реестр, без «разрешения на конец месяца».'),
    (N'rds.check.calcSubjectJoin',                N'kz', N'{join} қосылымы: есептеу ағынында үлгі құжаты жоқ, рұқсатты жолдан алады (_PermitId). Рұқсатты немесе тізілімді «ай соңындағы рұқсатсыз» қосыңыз.'),
    (N'rds.check.calcSubjectService',             N'ru', N'У потока расчёта есть только период: служебное значение {service} недоступно.'),
    (N'rds.check.calcSubjectService',             N'kz', N'Есептеу ағынында тек кезең бар: {service} қызметтік мәні қолжетімсіз.'),
    (N'rds.coverage.calcSubjectUnknown',          N'ru', N'Потока расчёта {subject} нет: набор не получает из него строк.'),
    (N'rds.coverage.calcSubjectUnknown',          N'kz', N'{subject} есептеу ағыны жоқ: жиынтық одан жол алмайды.'),
    (N'rds.coverage.calcSubjectInactive',         N'ru', N'Поток расчёта {subject} отключён: его строки больше не обновляются.'),
    (N'rds.coverage.calcSubjectInactive',         N'kz', N'{subject} есептеу ағыны өшірілген: оның жолдары енді жаңартылмайды.'),
    (N'rds.coverage.calcColumnGone',              N'ru', N'Колонки {column} нет среди колонок вью потока расчёта {subject}: она приходит пустой.'),
    (N'rds.coverage.calcColumnGone',              N'kz', N'{column} бағаны {subject} есептеу ағыны көрінісінің бағандарында жоқ: ол бос келеді.'),
    (N'piflow.chainCalcBranch',                   N'ru', N'Источник {ordinal}: поток расчёта {code}'),
    (N'piflow.chainCalcBranch',                   N'kz', N'{ordinal}-дереккөз: {code} есептеу ағыны'),
    (N'piflow.chainCalcColumn',                   N'ru', N'Колонка вью потока {column}'),
    (N'piflow.chainCalcColumn',                   N'kz', N'Ағын көрінісінің {column} бағаны'),
    (N'piflow.chainCalcColumnFrom',               N'ru', N'{kind}: {source}'),
    (N'piflow.chainCalcColumnFrom',               N'kz', N'{kind}: {source}'),
    (N'piflow.chainCalcMethodology',              N'ru', N'Методология потока: {methodology}'),
    (N'piflow.chainCalcMethodology',              N'kz', N'Ағын әдістемесі: {methodology}'),
    (N'piflow.chainCalcMissing',                  N'ru', N'Потока расчёта нет.'),
    (N'piflow.chainCalcMissing',                  N'kz', N'Есептеу ағыны жоқ.'),
    (N'piflow.chainCalcInactive',                 N'ru', N'Поток расчёта отключён.'),
    (N'piflow.chainCalcInactive',                 N'kz', N'Есептеу ағыны өшірілген.'),
    (N'piflow.chainCalcKind.Input',               N'ru', N'Вход'),
    (N'piflow.chainCalcKind.Input',               N'kz', N'Кіріс'),
    (N'piflow.chainCalcKind.Output',              N'ru', N'Результат методологии'),
    (N'piflow.chainCalcKind.Output',              N'kz', N'Әдістеме нәтижесі'),
    (N'piflow.chainCalcKind.Permit',              N'ru', N'Разрешение'),
    (N'piflow.chainCalcKind.Permit',              N'kz', N'Рұқсат'),
    (N'piflow.chainCalcKind.Service',             N'ru', N'Служебная'),
    (N'piflow.chainCalcKind.Service',             N'kz', N'Қызметтік')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- RDS:calc-subject ── кінець секції ──
