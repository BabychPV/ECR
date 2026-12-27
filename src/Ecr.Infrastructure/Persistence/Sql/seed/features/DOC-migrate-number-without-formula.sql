-- DOC:migrate-number-without-formula -- the preview names the calculated numbers that go with their formula: ru/kz (kz to be checked) --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'documents.migrateKindNumberWithoutFormula', N'ru', N'Формулы больше нет: рассчитанные числа будут убраны'),
    (N'documents.migrateKindTypedNotOnYearSheet', N'ru', N'Введено вместо формулы не в первом месяце: годовой лист это число не покажет'),
    (N'documents.migrateKindTypedNotOnYearSheet', N'kz', N'Формула орнына бірінші айдан кейін енгізілген: жылдық парақ бұл санды көрсетпейді'),
    (N'documents.migrateKindNumberWithoutFormula', N'kz', N'Формула енді жоқ: есептелген сандар алынады'),
    (N'documents.migrateKindNumberKeptWithoutFormula', N'ru', N'Формулы больше нет: числа отправленных, утверждённых и закрытых месяцев остаются и будут убраны, когда месяц снова откроют и рассчитают'),
    (N'documents.migrateKindNumberKeptWithoutFormula', N'kz', N'Формула енді жоқ: жіберілген, бекітілген және жабық айлардың сандары қалады, ай қайта ашылып есептелгенде алынады'),
    (N'documents.migrateKindCalculatedNumberInInput', N'ru', N'Столбец теперь для ввода: рассчитанные числа остаются, их можно исправить'),
    (N'documents.migrateKindCalculatedNumberInInput', N'kz', N'Баған енді енгізуге арналған: есептелген сандар қалады, оларды түзетуге болады'),
    (N'audit.reasonNoFormula', N'ru', N'Формулы для ячейки больше нет: рассчитанное число убрано'),
    (N'audit.reasonNoFormula', N'kz', N'Ұяшықтың формуласы енді жоқ: есептелген сан алынды'),
    (N'grid.typed.clear', N'ru', N'Очистить введённое число'),
    (N'grid.typed.clear', N'kz', N'Енгізілген санды тазалау'),
    (N'grid.typed.clearMany', N'ru', N'Очистить введённые числа ({count})'),
    (N'grid.typed.clearMany', N'kz', N'Енгізілген сандарды тазалау ({count})'),
    (N'grid.typed.dialogTitle', N'ru', N'Исправить введённое число'),
    (N'grid.typed.dialogTitle', N'kz', N'Енгізілген санды түзету'),
    (N'grid.typed.dialogBody', N'ru', N'Формулы для этой ячейки больше нет. Если число очистить, ячейка останется пустой и закроется для ввода.'),
    (N'grid.typed.dialogBody', N'kz', N'Бұл ұяшықтың формуласы енді жоқ. Санды тазаласаңыз, ұяшық бос қалады және енгізу үшін жабылады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'documents.migrateKindNumberWithoutFormula', N'en', N'No formula any more: the calculated numbers will be removed', 1),
    (N'documents.migrateKindTypedNotOnYearSheet', N'en', N'Typed over a formula after the first month: the year sheet will not show this number', 1),
    (N'documents.migrateKindNumberKeptWithoutFormula', N'en', N'No formula any more: the numbers of submitted, approved and closed months stay and are removed when the month is opened again and calculated', 1),
    (N'documents.migrateKindCalculatedNumberInInput', N'en', N'The column is for typing now: the calculated numbers stay and can be corrected', 1),
    (N'audit.reasonNoFormula', N'en', N'The cell has no formula any more: the calculated number was removed', 1),
    (N'grid.typed.clear', N'en', N'Clear the typed number', 1),
    (N'grid.typed.clearMany', N'en', N'Clear the typed numbers ({count})', 1),
    (N'grid.typed.dialogTitle', N'en', N'Correct the typed number', 1),
    (N'grid.typed.dialogBody', N'en', N'This cell has no formula any more. If you clear the number, the cell stays empty and is closed for typing.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
