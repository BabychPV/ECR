-- DOC:column-after-approval -- a column added to the template after some months were approved: ru/kz --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.columnAfterApproval', N'ru', N'Добавлена после утверждения'),
    (N'grid.columnAfterApproval', N'kz', N'Бекітілгеннен кейін қосылған'),
    (N'grid.columnAfterApprovalYear', N'ru', N'Нет в: {months}'),
    (N'grid.columnAfterApprovalYear', N'kz', N'Мұнда жоқ: {months}'),
    (N'grid.columnAfterApprovalHint', N'ru', N'Эти периоды утверждены до того, как добавлена колонка: {months}. В них она пустая и не меняет утверждённое; в остальных периодах она действует. Чтобы использовать её в таком периоде, верните этот период в работу.'),
    (N'grid.columnAfterApprovalHint', N'kz', N'Бұл кезеңдер баған қосылғанға дейін бекітілген: {months}. Оларда баған бос және бекітілгенді өзгертпейді; қалған кезеңдерде ол қолданылады. Оны осындай кезеңде қолдану үшін сол кезеңді жұмысқа қайтарыңыз.'),
    (N'documents.migrateKindColumnAfterApproval', N'ru', N'Новая колонка: утверждённые периоды остаются без неё'),
    (N'documents.migrateKindColumnAfterApproval', N'kz', N'Жаңа баған: бекітілген кезеңдер онсыз қалады'),
    (N'err.ECR-DOC-0409.migrateLockedNewCalculated', N'ru', N'В новой версии утверждённые периоды показали бы в новых колонках число, которое никто не утверждал: {columns}. Периоды: {months}. Верните эти периоды в работу, перенесите документы и утвердите периоды снова. Либо добавьте результаты в эти колонки в шаблоне следующего года.'),
    (N'err.ECR-DOC-0409.migrateLockedNewCalculated', N'kz', N'Жаңа нұсқада бекітілген кезеңдер жаңа бағандарда ешкім бекітпеген санды көрсетер еді: {columns}. Кезеңдер: {months}. Осы кезеңдерді жұмысқа қайтарып, құжаттарды көшіріңіз де, кезеңдерді қайта бекітіңіз. Немесе бұл бағандарға нәтижелерді келесі жылдың үлгісінде қосыңыз.'),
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
    (N'grid.columnAfterApprovalHint', N'en', N'These periods were approved before this column was added: {months}. The column is empty there and does not change what was approved; the other periods use it. To use it in one of these periods, return that period to work.', 1),
    (N'documents.migrateKindColumnAfterApproval', N'en', N'New column: approved periods stay without it', 1),
    (N'err.ECR-DOC-0409.migrateLockedNewCalculated', N'en', N'In the new version approved periods would show a number nobody approved in these new columns: {columns}. Periods: {months}. Return these periods to work, move the documents, then approve the periods again. Or add the results to these columns in the template of the next year.', 1),
    (N'err.ECR-SUB-4221.requiredAddedAfterSubmission', N'en', N'The sheet cannot be approved: required columns were added to the template after it was submitted, and they are empty: {columns} (cells: {messageCount}). Fill them in, or return the sheet for correction so that its author fills them in.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- DOC:column-after-approval -- end of section --
