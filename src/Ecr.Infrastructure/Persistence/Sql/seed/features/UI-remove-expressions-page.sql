-- UI:remove-expressions-page ── прибрані ключі сторінки Expressions (/admin/expressions прибрано; слово людини P-1208-NO-EXPRESSIONS) ──
INSERT INTO #UiRemoved ([Key], Lang, OldVal)
SELECT v.[Key], v.Lang, v.OldVal
  FROM (VALUES
    (N'nav.expressions', N'en', N'Expressions'),
    (N'nav.expressions', N'ru', N'Выражения'),
    (N'nav.expressions', N'kz', N'Өрнектер'),
    (N'expressions.title', N'en', N'Expression editor'),
    (N'expressions.title', N'ru', N'Редактор выражений'),
    (N'expressions.title', N'kz', N'Өрнек редакторы'),
    (N'expressions.dialect', N'en', N'Dialect'),
    (N'expressions.dialect', N'ru', N'Диалект'),
    (N'expressions.dialect', N'kz', N'Диалект'),
    (N'expressions.dialectTemplate', N'en', N'Template formula'),
    (N'expressions.dialectTemplate', N'ru', N'Формула шаблона'),
    (N'expressions.dialectTemplate', N'kz', N'Үлгі формуласы'),
    (N'expressions.dialectMethodology', N'en', N'Methodology formula'),
    (N'expressions.dialectMethodology', N'ru', N'Формула методики'),
    (N'expressions.dialectMethodology', N'kz', N'Әдістеме формуласы'),
    (N'expressions.templateVersion', N'en', N'Template version'),
    (N'expressions.templateVersion', N'ru', N'Версия шаблона'),
    (N'expressions.templateVersion', N'kz', N'Үлгі нұсқасы'),
    (N'expressions.methodologyVersion', N'en', N'Methodology version'),
    (N'expressions.methodologyVersion', N'ru', N'Версия методики'),
    (N'expressions.methodologyVersion', N'kz', N'Әдістеме нұсқасы'),
    (N'expressions.anyVersion', N'en', N'Syntax only'),
    (N'expressions.anyVersion', N'ru', N'Только синтаксис'),
    (N'expressions.anyVersion', N'kz', N'Тек синтаксис'),
    (N'expressions.editorLabel', N'en', N'Expression'),
    (N'expressions.editorLabel', N'ru', N'Выражение'),
    (N'expressions.editorLabel', N'kz', N'Өрнек'),
    (N'expressions.findings', N'en', N'Findings: {count}'),
    (N'expressions.findings', N'ru', N'Замечания: {count}'),
    (N'expressions.findings', N'kz', N'Ескертпелер: {count}'),
    (N'expressions.noFindings', N'en', N'No findings'),
    (N'expressions.noFindings', N'ru', N'Замечаний нет'),
    (N'expressions.noFindings', N'kz', N'Ескертпелер жоқ'),
    (N'expressions.startTyping', N'en', N'Type an expression'),
    (N'expressions.startTyping', N'ru', N'Введите выражение'),
    (N'expressions.startTyping', N'kz', N'Өрнекті енгізіңіз'),
    (N'expressions.startTypingHint', N'en', N'It is checked exactly as publishing would check it.'),
    (N'expressions.startTypingHint', N'ru', N'Оно проверяется точно так же, как при публикации.'),
    (N'expressions.startTypingHint', N'kz', N'Ол жариялау кезіндегідей дәл тексеріледі.'),
    (N'expressions.skippedTitle', N'en', N'Not checked here'),
    (N'expressions.skippedTitle', N'ru', N'Здесь не проверяется'),
    (N'expressions.skippedTitle', N'kz', N'Мұнда тексерілмейді'),
    (N'expressions.check.Cycle', N'en', N'cycles between formulas — a property of the whole version, not of one expression'),
    (N'expressions.check.Cycle', N'ru', N'циклы между формулами — свойство всей версии, а не отдельного выражения'),
    (N'expressions.check.Cycle', N'kz', N'формулалар арасындағы циклдер — жеке өрнектің емес, бүкіл нұсқаның қасиеті'),
    (N'expressions.check.References', N'en', N'references to sheets, tables, rows and columns'),
    (N'expressions.check.References', N'ru', N'ссылки на листы, таблицы, строки и столбцы'),
    (N'expressions.check.References', N'kz', N'парақтарға, кестелерге, жолдар мен бағандарға сілтемелер'),
    (N'expressions.check.Types', N'en', N'type compatibility'),
    (N'expressions.check.Types', N'ru', N'совместимость типов'),
    (N'expressions.check.Types', N'kz', N'түрлердің үйлесімділігі'),
    (N'expressions.check.Units', N'en', N'unit compatibility'),
    (N'expressions.check.Units', N'ru', N'совместимость единиц измерения'),
    (N'expressions.check.Units', N'kz', N'өлшем бірліктерінің үйлесімділігі')
       ) AS v ([Key], Lang, OldVal)
OPTION (RECOMPILE);
GO
-- UI:remove-expressions-page ── кінець секції ──
-- UI:remove-expressions-page ── групи бічного меню Interfaces і Reports (людина 08.12), ru/kz ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'nav.group.interfaces', N'ru', N'Интерфейсы'),
    (N'nav.group.interfaces', N'kz', N'Интерфейстер'),
    (N'nav.group.reports', N'ru', N'Отчёты'),
    (N'nav.group.reports', N'kz', N'Есептер')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- UI:remove-expressions-page ── групи бічного меню Interfaces і Reports, en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'nav.group.interfaces', N'en', N'Interfaces', 1),
    (N'nav.group.reports', N'en', N'Reports', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
