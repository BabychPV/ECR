-- PROJECTS:restore-mails ── ✎ restore-tails (етап 7, порція 2): листи ночі повернення з архіву й причина попереднього перегляду ──
-- Ніч лише з поверненнями теж оголошується (о {startsAt}, UTC) і відкладається листом — тому, хто просив повернення, і
-- власнику проєкту (без нього — ролям з керуванням). «Вікно продовжено» — варіант листа «повернуто», коли нічна перевірка
-- П9 продовжила запитане вікно до дня повернення + 7 днів. ⚠ kz — робочий переклад, на звірку термінологу.
-- {projects} — код проєкту; {reason} у «відкладено» — задачі, що не завершились; {windowEnds} — останній день вікна.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'notifications.archiveTransfer.restoreAnnounced.subject', N'en', N'ECR: project {projects} returns from the archive tonight', 1),
    (N'notifications.archiveTransfer.restoreAnnounced.body', N'en', N'At {startsAt} the year {year} of project {projects} starts returning from the archive storage, as requested. Background jobs pause and editing is unavailable until the return is finished; you will get a separate message when the project is back in work.', 1),
    (N'notifications.archiveTransfer.restoreDeferred.subject', N'en', N'ECR: return of project {projects} from the archive postponed', 1),
    (N'notifications.archiveTransfer.restoreDeferred.body', N'en', N'The year {year} of project {projects} was not returned from the archive tonight: background jobs were still running ({reason}). Nothing has been changed; the request stays queued and will be carried out next night. Until then the project stays archived.', 1),
    (N'notifications.archiveTransfer.restoreDeferredHeld.body', N'en', N'The year {year} of project {projects} was not returned from the archive tonight: another session of the database is working with the archive or has kept it locked. Nothing has been changed; the request stays queued and is tried again every night. If the project is not back in work the next day, ask the database administrator to find that session and to end it when it is idle: operations runbook, error 50025. You will not get this message again every night.', 1),
    (N'notifications.archiveTransfer.unarchivedWindowExtended.subject', N'en', N'ECR: project {projects} is back from the archive (window extended)', 1),
    (N'notifications.archiveTransfer.unarchivedWindowExtended.body', N'en', N'Project {projects} (year {year}) has been returned from the archive to work. Reason: {reason}. The requested project window would have ended less than 7 days after the return, so it has been extended: the project window now lasts until {windowEnds}. The data of the year are back in the working storage for all projects of that year; the other projects stay archived.', 1),
    (N'projects.archiveTransferPreview.restorePending', N'en', N'Year {year}: {projects} — waiting to be returned from the archive, not moved tonight', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'notifications.archiveTransfer.restoreAnnounced.subject', N'ru', N'ECR: проект {projects} возвращается из архива этой ночью'),
    (N'notifications.archiveTransfer.restoreAnnounced.subject', N'kz', N'ECR: {projects} жобасы бүгін түнде мұрағаттан қайтарылады'),
    (N'notifications.archiveTransfer.restoreAnnounced.body', N'ru', N'В {startsAt} по запросу начинается возврат года {year} проекта {projects} из архивного хранилища. Фоновые задачи приостанавливаются, редактирование недоступно до конца возврата; когда проект вернётся в работу, придёт отдельное письмо.'),
    (N'notifications.archiveTransfer.restoreAnnounced.body', N'kz', N'{startsAt} уақытында сұрау бойынша {projects} жобасының {year} жылын мұрағат қоймасынан қайтару басталады. Қайтару аяқталғанша фондық тапсырмалар тоқтатылады, өңдеу қолжетімсіз; жоба жұмысқа қайтқанда бөлек хат келеді.'),
    (N'notifications.archiveTransfer.restoreDeferred.subject', N'ru', N'ECR: возврат проекта {projects} из архива отложен'),
    (N'notifications.archiveTransfer.restoreDeferred.subject', N'kz', N'ECR: {projects} жобасын мұрағаттан қайтару кейінге қалдырылды'),
    (N'notifications.archiveTransfer.restoreDeferred.body', N'ru', N'Год {year} проекта {projects} этой ночью не возвращён из архива: фоновые задачи ещё выполнялись ({reason}). Ничего не изменено; запрос остаётся в очереди и будет выполнен следующей ночью. До тех пор проект остаётся в архиве.'),
    (N'notifications.archiveTransfer.restoreDeferred.body', N'kz', N'{projects} жобасының {year} жылы бүгін түнде мұрағаттан қайтарылмады: фондық тапсырмалар әлі орындалып жатты ({reason}). Ештеңе өзгертілмеді; сұрау кезекте қалады және келесі түнде орындалады. Оған дейін жоба мұрағатта қалады.'),
    (N'notifications.archiveTransfer.restoreDeferredHeld.body', N'ru', N'Год {year} проекта {projects} этой ночью не возвращён из архива: с архивом работает или держит его заблокированным другой сеанс базы данных. Ничего не изменено; запрос остаётся в очереди, и каждую ночь попытка повторяется. Если на следующий день проект не вернулся в работу, попросите администратора базы данных найти этот сеанс и завершить его, если он простаивает: руководство по эксплуатации, ошибка 50025. Каждую ночь это письмо повторяться не будет.'),
    (N'notifications.archiveTransfer.restoreDeferredHeld.body', N'kz', N'{projects} жобасының {year} жылы бүгін түнде мұрағаттан қайтарылмады: мұрағатпен деректер қорының басқа сеансы жұмыс істеп жатыр немесе оны құлыптап тұр. Ештеңе өзгертілмеді; сұрау кезекте қалады, әрекет әр түнде қайталанады. Келесі күні жоба жұмысқа қайтпаса, деректер қорының әкімшісінен осы сеансты тауып, ол бос тұрса, аяқтауды сұраңыз: пайдалану нұсқаулығы, 50025 қатесі. Бұл хат әр түнде қайталанбайды.'),
    (N'notifications.archiveTransfer.unarchivedWindowExtended.subject', N'ru', N'ECR: проект {projects} возвращён из архива (окно продлено)'),
    (N'notifications.archiveTransfer.unarchivedWindowExtended.subject', N'kz', N'ECR: {projects} жобасы мұрағаттан қайтарылды (терезе ұзартылды)'),
    (N'notifications.archiveTransfer.unarchivedWindowExtended.body', N'ru', N'Проект {projects} (год {year}) возвращён из архива в работу. Причина: {reason}. Запрошенное окно проекта закончилось бы раньше чем через 7 дней после возврата, поэтому оно продлено: окно проекта теперь длится до {windowEnds}. Данные года снова в рабочем хранилище для всех проектов этого года; остальные проекты остаются в архиве.'),
    (N'notifications.archiveTransfer.unarchivedWindowExtended.body', N'kz', N'{projects} жобасы ({year} жыл) мұрағаттан жұмысқа қайтарылды. Себебі: {reason}. Сұралған жоба терезесі қайтарудан кейін 7 күннен ерте аяқталар еді, сондықтан ол ұзартылды: жоба терезесі енді {windowEnds} дейін созылады. Жылдың деректері сол жылдың барлық жобалары үшін қайтадан жұмыс қоймасында; қалған жобалар мұрағатта қалады.'),
    (N'projects.archiveTransferPreview.restorePending', N'ru', N'Год {year}: {projects} — ожидает возврата из архива, этой ночью не переносится'),
    (N'projects.archiveTransferPreview.restorePending', N'kz', N'{year} жыл: {projects} — мұрағаттан қайтаруды күтуде, бүгін түнде көшірілмейді')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PROJECTS:restore-mails ── кінець секції ──
