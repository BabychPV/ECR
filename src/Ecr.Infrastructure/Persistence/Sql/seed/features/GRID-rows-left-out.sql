-- GRID:rows-left-out -- F13: rows added after a month was approved are not in it, and the person who adds them is told.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.rowsLeftOut', N'en', N'Added, but not to these months: {months}. They are approved, and an approved month does not change by itself. Rows left out there: {rows}. Sums of the whole year leave them out too while the first period of the year is approved. To count the rows, have the month returned to work.', 1),
    (N'grid.rowsLeftOutAndHidden', N'en', N'Added, but not to these months: {months}, nor to others your role does not show. They are approved, and an approved month does not change by itself. Rows left out there: {rows}. Sums of the whole year leave them out too while the first period of the year is approved. To count the rows, have the month returned to work; a person with access to all months of the document sees which others there are.', 1),
    (N'grid.rowsLeftOutHidden', N'en', N'Added, but not to every month: some months your role does not show are approved, and an approved month does not change by itself. Rows left out there: {rows}. To count them, ask a person with access to all months of the document: they see which months these are and can have them returned to work.', 1),
    (N'grid.rowsLeftOutMore', N'en', N'{rows} and {count} more', 1),
    (N'grid.rowAfterApproval', N'en', N'This row was added after the first period of the year was approved, so this number is in no sum yet. To count it, return that period to work, then approve it again.', 1),
    (N'audit.reasonLateRowsLeftOut', N'en', N'Rows added after the approval of the first period of the year are not counted until that period is returned to work', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.rowsLeftOut', N'ru', N'Добавлено, но не в эти месяцы: {months}. Они утверждены, а утверждённый месяц сам не меняется. Строки, которых там нет: {rows}. Суммы за весь год их тоже не учитывают, пока утверждён первый период года. Чтобы строки учитывались, попросите вернуть месяц в работу.'),
    (N'grid.rowsLeftOutAndHidden', N'ru', N'Добавлено, но не в эти месяцы: {months}, и не в другие, которых ваша роль не показывает. Они утверждены, а утверждённый месяц сам не меняется. Строки, которых там нет: {rows}. Суммы за весь год их тоже не учитывают, пока утверждён первый период года. Чтобы строки учитывались, попросите вернуть месяц в работу; какие ещё это месяцы, видит тот, у кого есть доступ ко всем месяцам документа.'),
    (N'grid.rowsLeftOutHidden', N'ru', N'Добавлено, но не во все месяцы: некоторые месяцы, которых ваша роль не показывает, утверждены, а утверждённый месяц сам не меняется. Строки, которых там нет: {rows}. Чтобы они учитывались, обратитесь к тому, у кого есть доступ ко всем месяцам документа: он видит, какие это месяцы, и может попросить вернуть их в работу.'),
    (N'grid.rowsLeftOutMore', N'ru', N'{rows} и ещё {count}'),
    (N'grid.rowAfterApproval', N'ru', N'Строка добавлена после утверждения первого периода года, поэтому это число пока не входит в суммы. Чтобы оно вошло, верните этот период в работу и утвердите его снова.'),
    (N'audit.reasonLateRowsLeftOut', N'ru', N'Строки, добавленные после утверждения первого периода года, не учтены, пока этот период не вернут в работу'),
    (N'audit.reasonLateRowsLeftOut', N'kz', N'Жылдың бірінші кезеңі бекітілгеннен кейін қосылған жолдар сол кезең жұмысқа қайтарылғанша есептелмейді'),
    (N'grid.rowsLeftOut', N'kz', N'Қосылды, бірақ мына айларға емес: {months}. Олар бекітілген, ал бекітілген ай өздігінен өзгермейді. Онда жоқ жолдар: {rows}. Жылдың бірінші кезеңі бекітулі тұрғанда, бүкіл жылдың қосындылары да оларды есептемейді. Жолдар есептелуі үшін айды жұмысқа қайтаруды сұраңыз.'),
    (N'grid.rowsLeftOutAndHidden', N'kz', N'Қосылды, бірақ мына айларға емес: {months}, сондай-ақ рөліңіз көрсетпейтін басқа айларға да емес. Олар бекітілген, ал бекітілген ай өздігінен өзгермейді. Онда жоқ жолдар: {rows}. Жылдың бірінші кезеңі бекітулі тұрғанда, бүкіл жылдың қосындылары да оларды есептемейді. Жолдар есептелуі үшін айды жұмысқа қайтаруды сұраңыз; басқа қай айлар екенін құжаттың барлық айларына қолжетімділігі бар адам көреді.'),
    (N'grid.rowsLeftOutHidden', N'kz', N'Қосылды, бірақ барлық айға емес: рөліңіз көрсетпейтін кейбір айлар бекітілген, ал бекітілген ай өздігінен өзгермейді. Онда жоқ жолдар: {rows}. Олар есептелуі үшін құжаттың барлық айларына қолжетімділігі бар адамға хабарласыңыз: ол қай айлар екенін көреді және оларды жұмысқа қайтаруды сұрай алады.'),
    (N'grid.rowsLeftOutMore', N'kz', N'{rows} және тағы {count}'),
    (N'grid.rowAfterApproval', N'kz', N'Жол жылдың бірінші кезеңі бекітілгеннен кейін қосылған, сондықтан бұл сан әзірше қосындыларға кірмейді. Кіруі үшін сол кезеңді жұмысқа қайтарып, қайта бекітіңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
