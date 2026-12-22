-- SRCDOC:generic-reader ── ru/kz: integ-source-doc-reader-generic (Q3) — DOCVALUE on a source table without month columns is rejected with a clear error; own portion ──
-- ⚠ kz — working translation, to be checked by a terminologist.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-TMPL-0422.calculatedRowNotAddressed', N'ru', N'Таблица {tableCode}: ни одно короткое имя формулы не заполняет расчётные строки {rows} — нет цели формулы (calculationTarget) или она общая с другой строкой. Задайте каждой строке свою цель (сам ключ строки, если формулы используют полный ключ).'),
    (N'err.ECR-TMPL-0422.calculatedRowNotAddressed', N'kz', N'{tableCode} кестесі: {rows} есептік жолдарын формуланың ешбір қысқа атауы толтырмайды — формула мақсаты (calculationTarget) жоқ немесе ол басқа жолмен ортақ. Әр жолға өз мақсатын беріңіз (формулалар толық кілтті қолданса — жолдың кілтін).'),
    (N'err.ECR-TMPL-0422.calculationTargetTooLong', N'ru', N'Имя цели формулы строки {rowKey} содержит {length} символов — больше допустимых {max}.'),
    (N'err.ECR-TMPL-0422.calculationTargetTooLong', N'kz', N'{rowKey} жолының формула мақсатының атауы {length} таңбадан тұрады — рұқсат етілген {max}-дан көп.'),
    (N'expr.sourceTableNoMonthColumns', N'ru', N'В таблице «{table}» шаблона «{template}» нет месячных колонок: {function} читает только таблицы, где колонки — месяцы.'),
    (N'expr.sourceTableNoMonthColumns', N'kz', N'«{template}» үлгісінің «{table}» кестесінде ай бағандары жоқ: {function} тек бағандары ай болып табылатын кестелерді оқиды.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- SRCDOC:generic-reader ── кінець секції ──

-- SRCDOC:generic-reader ── en: the same portion in English (ru/kz — above) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-TMPL-0422.calculatedRowNotAddressed', N'en', N'Table {tableCode}: no short formula name fills the calculated rows {rows}: they have no formula target (calculationTarget) or share it with another row. Set a target of its own for each row (the row key itself, if the formulas use the full key).', 1),
    (N'err.ECR-TMPL-0422.calculationTargetTooLong', N'en', N'The formula target name of row {rowKey} has {length} characters, more than the allowed {max}.', 1),
    (N'expr.sourceTableNoMonthColumns', N'en', N'Table "{table}" of template "{template}" has no month columns: {function} reads only tables whose columns are months.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- SRCDOC:generic-reader ── кінець секції ──

-- SRCDOC:generic-reader ── changed texts: the DOCVALUE checks no longer name one source template ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'expr.sourceTemplateMustBeLiteral', N'en', N'The source template of {function} must be a string literal such as ''HSE400''.', N'The source template of {function} must be a string literal: the code of a template.'),
    (N'expr.sourceTemplateMustBeLiteral', N'ru', N'Шаблон-источник в {function} должен быть строковым литералом, например ''HSE400''.', N'Шаблон-источник в {function} должен быть строковым литералом — кодом шаблона.'),
    (N'expr.sourceTemplateMustBeLiteral', N'kz', N'{function} ішіндегі бастапқы үлгі ''HSE400'' сияқты жолдық литерал болуы тиіс.', N'{function} ішіндегі бастапқы үлгі жолдық литерал — үлгі коды болуы тиіс.'),
    (N'expr.sourceTemplateUnknown', N'en', N'"{template}" is not a source template: {function} reads a template with one document per project (HSE400).', N'"{template}" is not a source template: {function} reads a template with one document per project.'),
    (N'expr.sourceTemplateUnknown', N'ru', N'«{template}» — не шаблон-источник: {function} читает шаблон с одним документом на проект (HSE400).', N'«{template}» — не шаблон-источник: {function} читает шаблон с одним документом на проект.'),
    (N'expr.sourceTemplateUnknown', N'kz', N'«{template}» — бастапқы үлгі емес: {function} жобаға бір құжаты бар үлгіні оқиды (HSE400).', N'«{template}» — бастапқы үлгі емес: {function} жобаға бір құжаты бар үлгіні оқиды.')
       ) AS v ([Key], Lang, OldVal, NewVal);
GO
-- SRCDOC:generic-reader ── кінець секції ──
