-- PROJECTS:archive-transfer ── ✎ project-window (етап 7, порція 2, P7a): листи нічного перенесення року в архів, назва задачі ──
-- ⚠ kz — робочий переклад, на звірку термінологу. {projects} — коди проєктів року через кому; {startsAt} — UTC.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'notifications.archiveTransfer.announced.subject', N'en', N'ECR: year {year} moves to the archive tonight', 1),
    (N'notifications.archiveTransfer.announced.body',    N'en', N'At {startsAt} the year {year} of projects {projects} moves to the archive storage. Background jobs pause until the move is finished; the documents of these projects stay read-only, and reports keep showing the year.', 1),
    (N'notifications.archiveTransfer.done.subject',      N'en', N'ECR: year {year} is in the archive', 1),
    (N'notifications.archiveTransfer.done.body',         N'en', N'The year {year} of projects {projects} has been moved to the archive storage in {duration} ({rowsMoved} rows). Reports and documents now read it from the archive.', 1),
    (N'notifications.archiveTransfer.deferred.subject',  N'en', N'ECR: archive move of year {year} postponed', 1),
    (N'notifications.archiveTransfer.deferred.body',     N'en', N'The year {year} of projects {projects} was not moved to the archive tonight: background jobs were still running ({reason}). Nothing has been changed; the next attempt is tomorrow night.', 1),
    (N'notifications.archiveTransfer.failed.subject',    N'en', N'ECR: archive move of year {year} failed', 1),
    (N'notifications.archiveTransfer.failed.body',       N'en', N'The year {year} of projects {projects} could not be moved to the archive ({reason}). The data stay where they were; an administrator should check the maintenance log.', 1),
    (N'jobs.kind.archiveTransfer',                       N'en', N'Nightly archive move', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'notifications.archiveTransfer.announced.subject', N'ru', N'ECR: год {year} переносится в архив этой ночью'),
    (N'notifications.archiveTransfer.announced.subject', N'kz', N'ECR: {year} жылы бүгін түнде мұрағатқа көшіріледі'),
    (N'notifications.archiveTransfer.announced.body',    N'ru', N'В {startsAt} год {year} проектов {projects} переносится в архивное хранилище. Фоновые задачи приостанавливаются до конца переноса; документы этих проектов остаются только для чтения, отчёты продолжают показывать год.'),
    (N'notifications.archiveTransfer.announced.body',    N'kz', N'{startsAt} уақытында {projects} жобаларының {year} жылы мұрағат қоймасына көшіріледі. Көшіру аяқталғанша фондық тапсырмалар тоқтатылады; бұл жобалардың құжаттары тек оқуға арналған, есептер жылды көрсетуді жалғастырады.'),
    (N'notifications.archiveTransfer.done.subject',      N'ru', N'ECR: год {year} перенесён в архив'),
    (N'notifications.archiveTransfer.done.subject',      N'kz', N'ECR: {year} жылы мұрағатқа көшірілді'),
    (N'notifications.archiveTransfer.done.body',         N'ru', N'Год {year} проектов {projects} перенесён в архивное хранилище за {duration} ({rowsMoved} строк). Отчёты и документы теперь читают его из архива.'),
    (N'notifications.archiveTransfer.done.body',         N'kz', N'{projects} жобаларының {year} жылы мұрағат қоймасына {duration} ішінде көшірілді ({rowsMoved} жол). Есептер мен құжаттар енді оны мұрағаттан оқиды.'),
    (N'notifications.archiveTransfer.deferred.subject',  N'ru', N'ECR: перенос года {year} в архив отложен'),
    (N'notifications.archiveTransfer.deferred.subject',  N'kz', N'ECR: {year} жылын мұрағатқа көшіру кейінге қалдырылды'),
    (N'notifications.archiveTransfer.deferred.body',     N'ru', N'Год {year} проектов {projects} этой ночью не перенесён в архив: фоновые задачи ещё выполнялись ({reason}). Ничего не изменено; следующая попытка — завтра ночью.'),
    (N'notifications.archiveTransfer.deferred.body',     N'kz', N'{projects} жобаларының {year} жылы бүгін түнде мұрағатқа көшірілмеді: фондық тапсырмалар әлі орындалып жатты ({reason}). Ештеңе өзгертілмеді; келесі әрекет — ертең түнде.'),
    (N'notifications.archiveTransfer.failed.subject',    N'ru', N'ECR: перенос года {year} в архив не удался'),
    (N'notifications.archiveTransfer.failed.subject',    N'kz', N'ECR: {year} жылын мұрағатқа көшіру сәтсіз аяқталды'),
    (N'notifications.archiveTransfer.failed.body',       N'ru', N'Год {year} проектов {projects} не удалось перенести в архив ({reason}). Данные остались на месте; администратору следует проверить журнал обслуживания.'),
    (N'notifications.archiveTransfer.failed.body',       N'kz', N'{projects} жобаларының {year} жылын мұрағатқа көшіру мүмкін болмады ({reason}). Деректер орнында қалды; әкімші қызмет көрсету журналын тексеруі керек.'),
    (N'jobs.kind.archiveTransfer',                       N'ru', N'Ночной перенос в архив'),
    (N'jobs.kind.archiveTransfer',                       N'kz', N'Мұрағатқа түнгі көшіру')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PROJECTS:archive-transfer ── кінець секції ──
