-- DOC:column-after-approval -- a column added to the template after some months were approved: ru/kz --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.columnAfterApproval', N'ru', N'Добавлена после утверждения'),
    (N'grid.columnAfterApproval', N'kz', N'Бекітілгеннен кейін қосылған'),
    (N'grid.columnAfterApprovalYear', N'ru', N'Нет в: {months}'),
    (N'grid.columnAfterApprovalYear', N'kz', N'Мұнда жоқ: {months}'),
    (N'grid.columnAfterApprovalHint', N'ru', N'Эти месяцы утверждены до того, как добавлена колонка: {months}. В них она пустая и не меняет утверждённое; в остальных месяцах она действует. Чтобы использовать её в таком месяце, верните этот месяц в работу.'),
    (N'grid.columnAfterApprovalHint', N'kz', N'Бұл айлар баған қосылғанға дейін бекітілген: {months}. Оларда баған бос және бекітілгенді өзгертпейді; қалған айларда ол қолданылады. Оны осындай айда қолдану үшін сол айды жұмысқа қайтарыңыз.'),
    (N'documents.migrateKindColumnAfterApproval', N'ru', N'Новая колонка: утверждённые месяцы остаются без неё'),
    (N'documents.migrateKindColumnAfterApproval', N'kz', N'Жаңа баған: бекітілген айлар онсыз қалады'),
    (N'err.ECR-DOC-0409.migrateLockedNewCalculated', N'ru', N'Новая версия добавляет вычисляемые колонки: {columns}. Утверждённые месяцы показали бы число, которое никто не утверждал: {months}. Добавьте эти колонки как заполняемые людьми или добавьте их в шаблоне следующего года. Либо верните эти месяцы в работу, перенесите документы и утвердите месяцы снова.'),
    (N'err.ECR-DOC-0409.migrateLockedNewCalculated', N'kz', N'Жаңа нұсқа есептелетін бағандар қосады: {columns}. Бекітілген айлар ешкім бекітпеген санды көрсетер еді: {months}. Бұл бағандарды адамдар толтыратын етіп қосыңыз немесе келесі жылдың үлгісінде қосыңыз. Немесе осы айларды жұмысқа қайтарып, құжаттарды көшіріңіз де, айларды қайта бекітіңіз.'),
    (N'err.ECR-SUB-4221.requiredAddedAfterSubmission', N'ru', N'Лист нельзя утвердить: после его подачи в шаблон добавлены обязательные колонки, и они пустые: {columns} (ячеек: {messageCount}). Заполните их или верните лист на исправление, чтобы их заполнил автор.'),
    (N'err.ECR-SUB-4221.requiredAddedAfterSubmission', N'kz', N'Парақты бекітуге болмайды: ол тапсырылғаннан кейін үлгіге міндетті бағандар қосылды және олар бос: {columns} (ұяшық: {messageCount}). Оларды толтырыңыз немесе авторы толтыруы үшін парақты түзетуге қайтарыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.columnAfterApproval', N'en', N'Added after the approval', 1),
    (N'grid.columnAfterApprovalYear', N'en', N'Not in {months}', 1),
    (N'grid.columnAfterApprovalHint', N'en', N'These months were approved before this column was added: {months}. The column is empty there and does not change what was approved; the other months use it. To use it in one of these months, return that month to work.', 1),
    (N'documents.migrateKindColumnAfterApproval', N'en', N'New column: approved months stay without it', 1),
    (N'err.ECR-DOC-0409.migrateLockedNewCalculated', N'en', N'The new version adds calculated columns: {columns}. Approved months would show a number nobody approved: {months}. Add the columns as ones that people fill in, or add them in the template of the next year. Or return these months to work, move the documents, then approve the months again.', 1),
    (N'err.ECR-SUB-4221.requiredAddedAfterSubmission', N'en', N'The sheet cannot be approved: required columns were added to the template after it was submitted, and they are empty: {columns} (cells: {messageCount}). Fill them in, or return the sheet for correction so that its author fills them in.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- DOC:column-after-approval -- end of section --
