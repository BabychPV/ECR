-- I18N:adapters-language ── причини збою прогону збору мовою читача (b29, adapters-language; людина 25.11 «не забувай про мову») ──
-- `CollectionRunner` писав у причину прогону (`itg.CollectionRun.ErrorMessage`) для сирого збою джерела й для непередбаченого
-- збою самого прогону АНГЛІЙСЬКИЙ текст параметром `detail`/`error` — на російському чи казахському інтерфейсі він стояв усередині
-- перекладеної рамки. Тепер — окремі ключі з параметрами; клієнт читає їх у `collectionRunMessage.ts`, сервер — `JobProgressMessageResolver`.
-- Нові ключі (наявні не змінювались), тому рядків `#UiChanged` немає.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.collectionSourceHttp', N'ru', N'источник ответил HTTP {status} (корреляция {correlation})'),
    (N'jobs.collectionSourceHttp', N'kz', N'дереккөз HTTP {status} жауап берді (корреляция {correlation})'),
    (N'jobs.collectionSourceDatabase', N'ru', N'ошибка базы данных прервала запрос к источнику; подробности — в журнале сервера (корреляция {correlation})'),
    (N'jobs.collectionSourceDatabase', N'kz', N'дерекқор қатесі дереккөзге сұрауды үзді; толық мәліметтер сервер журналында (корреляция {correlation})'),
    (N'jobs.collectionSourceUnexpected', N'ru', N'запрос к источнику завершился непредвиденной ошибкой ({code}); подробности — в журнале сервера (корреляция {correlation})'),
    (N'jobs.collectionSourceUnexpected', N'kz', N'дереккөзге сұрау күтпеген қатемен аяқталды ({code}); толық мәліметтер сервер журналында (корреляция {correlation})'),
    (N'jobs.collectionRunFailedInternal', N'ru', N'Запуск сбора завершился непредвиденной ошибкой ({type}, {code}); подробности — в журнале сервера по запуску {run}.'),
    (N'jobs.collectionRunFailedInternal', N'kz', N'Жинауды іске қосу күтпеген қатемен аяқталды ({type}, {code}); толық мәліметтер сервер журналында, іске қосу {run}.'),
    (N'jobs.collectionCloseFailedInternal', N'ru', N'Запуск сбора не удалось закрыть ({type}, {code}); подробности — в журнале сервера по запуску {run}.'),
    (N'jobs.collectionCloseFailedInternal', N'kz', N'Жинауды іске қосуды жабу мүмкін болмады ({type}, {code}); толық мәліметтер сервер журналында, іске қосу {run}.'),
    (N'jobs.collectionRuleFailedKeyed', N'ru', N'{code}: запуск сбора остановлен правилом. {message}'),
    (N'jobs.collectionRuleFailedKeyed', N'kz', N'{code}: жинауды іске қосуды ереже тоқтатты. {message}')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- I18N:adapters-language ── кінець секції ──
-- I18N:adapters-language-en ── en до секції вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.collectionSourceHttp', N'en', N'the source answered HTTP {status} (correlation {correlation})', 1),
    (N'jobs.collectionSourceDatabase', N'en', N'a database error interrupted the source request; the details are in the server log (correlation {correlation})', 1),
    (N'jobs.collectionSourceUnexpected', N'en', N'the source request failed with an unexpected error ({code}); the details are in the server log (correlation {correlation})', 1),
    (N'jobs.collectionRunFailedInternal', N'en', N'The collection run failed unexpectedly ({type}, {code}); the details are in the server log for run {run}.', 1),
    (N'jobs.collectionCloseFailedInternal', N'en', N'The collection run could not be closed ({type}, {code}); the details are in the server log for run {run}.', 1),
    (N'jobs.collectionRuleFailedKeyed', N'en', N'{code}: the collection run was stopped by a rule. {message}', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- I18N:adapters-language-en ── кінець секції ──
