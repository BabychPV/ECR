-- PROJECTS:archive-notify ── ✎ project-window (етап 7, порція 2, P2): листи «рік не готовий до архіву» і «заархівовано» ──
-- ⚠ kz — робочий переклад, на звірку термінологу. Рядки переліку аркушів ({sheets}) з переносами додає код.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'notifications.projectArchiveNotReady.subject',                    N'en', N'ECR: project {code} cannot be archived yet', 1),
    (N'notifications.projectArchiveNotReady.body',                       N'en', N'The window of project {code} is closed, but the year is not ready for the archive, so the project is not marked archived. Reasons: {reasons}. Sheets waiting ({count}):{sheets}Approve the submitted sheets, resubmit the returned ones or mark them as not submitted. Open the project: {link}', 1),
    (N'notifications.projectArchiveNotReady.sheetLine',                  N'en', N'- {document} / {sheet} ({period}): {status} - {link}', 1),
    (N'notifications.projectArchiveNotReady.statusNotSubmitted',         N'en', N'returned for rework', 1),
    (N'notifications.projectArchiveNotReady.statusSubmitted',            N'en', N'submitted, not approved', 1),
    (N'notifications.projectArchiveNotReady.more',                       N'en', N'... and {count} more: see the project.', 1),
    (N'notifications.projectArchiveNotReady.reason.windowOpen',          N'en', N'the project window is still open', 1),
    (N'notifications.projectArchiveNotReady.reason.openPeriods',         N'en', N'some months are not locked', 1),
    (N'notifications.projectArchiveNotReady.reason.documentReopens',     N'en', N'some months are reopened for single documents', 1),
    (N'notifications.projectArchiveNotReady.reason.notSubmitted',        N'en', N'some sheets returned for rework are not resubmitted', 1),
    (N'notifications.projectArchiveNotReady.reason.submittedNotApproved', N'en', N'some submitted sheets are not approved', 1),
    (N'notifications.projectArchiveNotReady.reason.recalculations',      N'en', N'recalculations are queued or running', 1),
    (N'notifications.projectArchiveNotReady.reason.streamSyncs',         N'en', N'stream synchronizations are queued or running', 1),
    (N'notifications.projectArchived.subject',                           N'en', N'ECR: project {code} is archived', 1),
    (N'notifications.projectArchived.body',                              N'en', N'Project {code} was marked archived automatically: its window is closed and every submitted sheet is approved or marked as not submitted. The data can no longer be edited. Open the project: {link}', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'notifications.projectArchiveNotReady.subject',                    N'ru', N'ECR: проект {code} пока нельзя архивировать'),
    (N'notifications.projectArchiveNotReady.subject',                    N'kz', N'ECR: {code} жобасын әзірге мұрағаттауға болмайды'),
    (N'notifications.projectArchiveNotReady.body',                       N'ru', N'Окно проекта {code} закрыто, но год не готов к архиву, поэтому проект не отмечен архивным. Причины: {reasons}. Ожидаемые листы ({count}):{sheets}Согласуйте поданные листы, подайте повторно возвращённые или отметьте их как неподаваемые. Открыть проект: {link}'),
    (N'notifications.projectArchiveNotReady.body',                       N'kz', N'{code} жобасының терезесі жабылды, бірақ жыл мұрағатқа дайын емес, сондықтан жоба мұрағаттық деп белгіленбеді. Себептері: {reasons}. Күтілетін парақтар ({count}):{sheets}Ұсынылған парақтарды келісіңіз, қайтарылғандарын қайта ұсыныңыз немесе оларды ұсынылмайтын деп белгілеңіз. Жобаны ашу: {link}'),
    (N'notifications.projectArchiveNotReady.sheetLine',                  N'ru', N'- {document} / {sheet} ({period}): {status} - {link}'),
    (N'notifications.projectArchiveNotReady.sheetLine',                  N'kz', N'- {document} / {sheet} ({period}): {status} - {link}'),
    (N'notifications.projectArchiveNotReady.statusNotSubmitted',         N'ru', N'возвращён на доработку'),
    (N'notifications.projectArchiveNotReady.statusNotSubmitted',         N'kz', N'пысықтауға қайтарылған'),
    (N'notifications.projectArchiveNotReady.statusSubmitted',            N'ru', N'подан, не согласован'),
    (N'notifications.projectArchiveNotReady.statusSubmitted',            N'kz', N'ұсынылған, келісілмеген'),
    (N'notifications.projectArchiveNotReady.more',                       N'ru', N'... и ещё {count}: смотрите проект.'),
    (N'notifications.projectArchiveNotReady.more',                       N'kz', N'... және тағы {count}: жобаны қараңыз.'),
    (N'notifications.projectArchiveNotReady.reason.windowOpen',          N'ru', N'окно проекта ещё открыто'),
    (N'notifications.projectArchiveNotReady.reason.windowOpen',          N'kz', N'жоба терезесі әлі ашық'),
    (N'notifications.projectArchiveNotReady.reason.openPeriods',         N'ru', N'есть незакрытые месяцы'),
    (N'notifications.projectArchiveNotReady.reason.openPeriods',         N'kz', N'жабылмаған айлар бар'),
    (N'notifications.projectArchiveNotReady.reason.documentReopens',     N'ru', N'есть месяцы, открытые для отдельных документов'),
    (N'notifications.projectArchiveNotReady.reason.documentReopens',     N'kz', N'жеке құжаттар үшін ашылған айлар бар'),
    (N'notifications.projectArchiveNotReady.reason.notSubmitted',        N'ru', N'есть возвращённые на доработку листы, не поданные повторно'),
    (N'notifications.projectArchiveNotReady.reason.notSubmitted',        N'kz', N'пысықтауға қайтарылып, қайта ұсынылмаған парақтар бар'),
    (N'notifications.projectArchiveNotReady.reason.submittedNotApproved', N'ru', N'есть поданные, но не согласованные листы'),
    (N'notifications.projectArchiveNotReady.reason.submittedNotApproved', N'kz', N'ұсынылған, бірақ келісілмеген парақтар бар'),
    (N'notifications.projectArchiveNotReady.reason.recalculations',      N'ru', N'есть пересчёты в очереди или в работе'),
    (N'notifications.projectArchiveNotReady.reason.recalculations',      N'kz', N'кезекте немесе орындалып жатқан қайта есептеулер бар'),
    (N'notifications.projectArchiveNotReady.reason.streamSyncs',         N'ru', N'есть синхронизации потоков в очереди или в работе'),
    (N'notifications.projectArchiveNotReady.reason.streamSyncs',         N'kz', N'кезекте немесе орындалып жатқан ағын синхрондаулары бар'),
    (N'notifications.projectArchived.subject',                           N'ru', N'ECR: проект {code} переведён в архив'),
    (N'notifications.projectArchived.subject',                           N'kz', N'ECR: {code} жобасы мұрағатқа ауыстырылды'),
    (N'notifications.projectArchived.body',                              N'ru', N'Проект {code} автоматически отмечен архивным: его окно закрыто, и каждый поданный лист согласован или отмечен как неподаваемый. Данные больше нельзя редактировать. Открыть проект: {link}'),
    (N'notifications.projectArchived.body',                              N'kz', N'{code} жобасы автоматты түрде мұрағаттық деп белгіленді: оның терезесі жабық және әр ұсынылған парақ келісілген немесе ұсынылмайтын деп белгіленген. Деректерді енді өңдеуге болмайды. Жобаны ашу: {link}')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PROJECTS:archive-notify ── кінець секції ──
