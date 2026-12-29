-- B80:hse400-direct-ref ── ru/kz: hse400-direct-ref P1 (людина 30.11 «ми маємо брати на пряму з документу!!»; P-1130-HSE400-NOSRC): DOCVALUE — перевірки редактора й публікації; у проєкті немає HSE400 — «немає даних» з причиною і блок подання; власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'expr.sourceValueArgumentText', N'ru', N'Аргументы {function} — текст: коды шаблона, таблицы и строки.'),
    (N'expr.sourceValueArgumentText', N'kz', N'{function} аргументтері — мәтін: үлгі, кесте және жол кодтары.'),
    (N'expr.sourceTemplateMustBeLiteral', N'ru', N'Шаблон-источник в {function} должен быть строковым литералом — кодом шаблона.'),
    (N'expr.sourceTemplateMustBeLiteral', N'kz', N'{function} ішіндегі бастапқы үлгі жолдық литерал — үлгі коды болуы тиіс.'),
    (N'expr.sourceTemplateUnknown', N'ru', N'«{template}» — не шаблон-источник: {function} читает шаблон с одним документом на проект.'),
    (N'expr.sourceTemplateUnknown', N'kz', N'«{template}» — бастапқы үлгі емес: {function} жобаға бір құжаты бар үлгіні оқиды.'),
    (N'expr.sourceTableUnknown', N'ru', N'В текущей версии шаблона «{template}» нет таблицы «{table}».'),
    (N'expr.sourceTableUnknown', N'kz', N'«{template}» үлгісінің ағымдағы нұсқасында «{table}» кестесі жоқ.'),
    (N'expr.sourceRowUnknown', N'ru', N'В таблице «{table}» шаблона «{template}» нет строки «{row}».'),
    (N'expr.sourceRowUnknown', N'kz', N'«{template}» үлгісінің «{table}» кестесінде «{row}» жолы жоқ.'),
    (N'err.ECR-SUB-4221.sourceProjectMissing', N'ru', N'Лист нельзя подать или утвердить: в проекте {projectCode} нет документа {template} за {year} год. Создайте {template} в этом проекте.'),
    (N'err.ECR-SUB-4221.sourceProjectMissing', N'kz', N'Парақты тапсыруға немесе бекітуге болмайды: {projectCode} жобасында {year} жылға {template} құжаты жоқ. Осы жобада {template} жасаңыз.'),
    (N'document.calcIssues.source.projectMissing.title', N'ru', N'В проекте нет документа-источника — нет исходных данных за {months}'),
    (N'document.calcIssues.source.projectMissing.title', N'kz', N'Жобада бастапқы құжат жоқ — {months} үшін бастапқы деректер жоқ'),
    (N'inspector.issues.calc.sourceProjectMissing.problem', N'ru', N'В проекте нет документа-источника за {months}'),
    (N'inspector.issues.calc.sourceProjectMissing.problem', N'kz', N'Жобада {months} үшін бастапқы құжат жоқ'),
    (N'inspector.issues.calc.sourceProjectMissing.why', N'ru', N'Формула читает только документ-источник своего проекта. Его нет, поэтому данных нет, а подача периода заблокирована. Создайте документ-источник в этом проекте.'),
    (N'inspector.issues.calc.sourceProjectMissing.why', N'kz', N'Формула тек өз жобасының бастапқы құжатын оқиды. Ол жоқ, сондықтан деректер жоқ, ал кезеңді тапсыру бұғатталған. Осы жобада бастапқы құжатты жасаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- B80:hse400-direct-ref ── кінець секції ──

-- B80:hse400-direct-ref ── en: та сама порція англійською (ru/kz — вище) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'expr.sourceValueArgumentText', N'en', N'The arguments of {function} are text: template, table and row codes.', 1),
    (N'expr.sourceTemplateMustBeLiteral', N'en', N'The source template of {function} must be a string literal: the code of a template.', 1),
    (N'expr.sourceTemplateUnknown', N'en', N'"{template}" is not a source template: {function} reads a template with one document per project.', 1),
    (N'expr.sourceTableUnknown', N'en', N'Template "{template}" has no table "{table}" in its current version.', 1),
    (N'expr.sourceRowUnknown', N'en', N'Table "{table}" of template "{template}" has no row "{row}".', 1),
    (N'err.ECR-SUB-4221.sourceProjectMissing', N'en', N'The sheet cannot be submitted or approved: project {projectCode} has no {template} document for {year}. Create a {template} in this project.', 1),
    (N'document.calcIssues.source.projectMissing.title', N'en', N'No source document in this project — there is no source data for {months}', 1),
    (N'inspector.issues.calc.sourceProjectMissing.problem', N'en', N'No source document in this project for {months}', 1),
    (N'inspector.issues.calc.sourceProjectMissing.why', N'en', N'The formula reads only the source document of its own project. There is none, so there is no data and submitting the period is blocked. Create the source document in this project.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- B80:hse400-direct-ref ── кінець секції ──
