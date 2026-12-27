-- AUDIT:version-path -- F187: the record of the path of a project through the versions of a template, as the Audit page names it.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'audit.entityLabel.Project.VersionPath', N'en', N'Project: columns before and after a move to another template version', 1),
    (N'audit.operationLabel.VersionPathKept', N'en', N'Kept so that typed numbers are recognised after the move', 1),
    (N'audit.reason.versionPath', N'en', N'Moved from version {from} to {to}. Columns with a new code: {columns}; columns that got months of their own: {months}. The system keeps the full list to recognise the numbers people typed before the move; nothing to do.', 1),
    (N'audit.reason.versionPathCut', N'en', N'Moved from version {from} to {to}. Columns with a new code: {columns}; columns that got months of their own: {months}. The list is too long and was not kept, so after the next move numbers typed before this one may be told apart less exactly. Before the next move look at the columns its preview names.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'audit.entityLabel.Project.VersionPath', N'ru', N'Проект: колонки до и после переноса на другую версию шаблона'),
    (N'audit.entityLabel.Project.VersionPath', N'kz', N'Жоба: үлгінің басқа нұсқасына көшіруге дейінгі және кейінгі бағандар'),
    (N'audit.operationLabel.VersionPathKept', N'ru', N'Сохранено, чтобы введённые числа узнавались после переноса'),
    (N'audit.operationLabel.VersionPathKept', N'kz', N'Енгізілген сандар көшіруден кейін танылуы үшін сақталды'),
    (N'audit.reason.versionPath', N'ru', N'Перенос с версии {from} на {to}. Колонок с новым кодом: {columns}; колонок, разложенных по месяцам: {months}. Полный список система хранит, чтобы узнавать числа, введённые до переноса; ничего делать не нужно.'),
    (N'audit.reason.versionPath', N'kz', N'{from} нұсқасынан {to} нұсқасына көшірілді. Коды жаңа бағандар: {columns}; айларға бөлінген бағандар: {months}. Толық тізімді жүйе көшіруге дейін енгізілген сандарды тану үшін сақтайды; ештеңе істеу қажет емес.'),
    (N'audit.reason.versionPathCut', N'ru', N'Перенос с версии {from} на {to}. Колонок с новым кодом: {columns}; колонок, разложенных по месяцам: {months}. Список слишком длинный и не сохранён, поэтому после следующего переноса числа, введённые до этого, могут узнаваться менее точно. Перед следующим переносом просмотрите колонки, которые назовёт предпросмотр.'),
    (N'audit.reason.versionPathCut', N'kz', N'{from} нұсқасынан {to} нұсқасына көшірілді. Коды жаңа бағандар: {columns}; айларға бөлінген бағандар: {months}. Тізім тым ұзын, сондықтан сақталмады: келесі көшіруден кейін бұған дейін енгізілген сандар дәл танылмауы мүмкін. Келесі көшіру алдында алдын ала қарау атаған бағандарды қараңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
