-- INT:source-timeout-next-step ── the catalogue, probe, preview and PI Web API timeouts say what to do when they repeat; existing databases get the new texts here ──
-- The texts themselves stay in 00-prelude.sql, CATALOG-en-base.sql and CALCSUBJ-src6-preview-bound.sql. kz is a working translation, for the terminologist.
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'err.ECR-INT-0503.catalogTimeout', N'en',
     N'Data source "{code}" did not return its catalog within {timeoutSeconds} s. Try again later.',
     N'Data source "{code}" did not return its catalog within {timeoutSeconds} s. Try again later. The source answers too slowly. If this repeats, ask the administrator to raise Integration:CatalogTimeoutSeconds in the settings of the ECR service above {timeoutSeconds} (60 at most) and to restart the service; if it is 60 already, only a faster answer of the source helps.'),
    (N'err.ECR-INT-0503.catalogTimeout', N'ru',
     N'Источник данных «{code}» не вернул каталог за {timeoutSeconds} с. Повторите попытку позже.',
     N'Источник данных «{code}» не вернул каталог за {timeoutSeconds} с. Повторите попытку позже. Источник отвечает слишком медленно. Если это повторяется, попросите администратора увеличить Integration:CatalogTimeoutSeconds в настройках службы ECR: больше {timeoutSeconds}, но не больше 60, и перезапустить службу; если уже стоит 60, поможет только более быстрый ответ самого источника.'),
    (N'err.ECR-INT-0503.catalogTimeout', N'kz',
     N'«{code}» деректер көзі каталогын {timeoutSeconds} с ішінде қайтармады. Кейінірек қайталап көріңіз.',
     N'«{code}» деректер көзі каталогын {timeoutSeconds} с ішінде қайтармады. Кейінірек қайталап көріңіз. Көз тым баяу жауап береді. Бұл қайталанса, әкімшіден ECR қызметінің баптауларында Integration:CatalogTimeoutSeconds мәнін {timeoutSeconds} санынан жоғары (ең көбі 60) арттыруды және қызметті қайта іске қосуды сұраңыз; мән қазірдің өзінде 60 болса, тек көздің өзі жылдамырақ жауап беруі көмектеседі.'),
    (N'err.ECR-INT-0503.probeTimeout', N'en',
     N'Data source "{code}" did not answer the probe within {timeoutSeconds} s. Try again later.',
     N'Data source "{code}" did not answer the probe within {timeoutSeconds} s. Try again later. The source answers too slowly. If this repeats, ask the administrator to raise Integration:CatalogTimeoutSeconds in the settings of the ECR service above {timeoutSeconds} (60 at most) and to restart the service; if it is 60 already, only a faster answer of the source helps.'),
    (N'err.ECR-INT-0503.probeTimeout', N'ru',
     N'Источник данных «{code}» не ответил на пробный запрос за {timeoutSeconds} с. Повторите попытку позже.',
     N'Источник данных «{code}» не ответил на пробный запрос за {timeoutSeconds} с. Повторите попытку позже. Источник отвечает слишком медленно. Если это повторяется, попросите администратора увеличить Integration:CatalogTimeoutSeconds в настройках службы ECR: больше {timeoutSeconds}, но не больше 60, и перезапустить службу; если уже стоит 60, поможет только более быстрый ответ самого источника.'),
    (N'err.ECR-INT-0503.probeTimeout', N'kz',
     N'«{code}» деректер көзі сынамалық сұрауға {timeoutSeconds} с ішінде жауап бермеді. Кейінірек қайталап көріңіз.',
     N'«{code}» деректер көзі сынамалық сұрауға {timeoutSeconds} с ішінде жауап бермеді. Кейінірек қайталап көріңіз. Көз тым баяу жауап береді. Бұл қайталанса, әкімшіден ECR қызметінің баптауларында Integration:CatalogTimeoutSeconds мәнін {timeoutSeconds} санынан жоғары (ең көбі 60) арттыруды және қызметті қайта іске қосуды сұраңыз; мән қазірдің өзінде 60 болса, тек көздің өзі жылдамырақ жауап беруі көмектеседі.'),
    (N'err.ECR-INT-0503.streamPreviewTimeout', N'en',
     N'The data source did not return rows within {timeoutSeconds} s, so the stream preview or check was not completed. Try again later or narrow the query.',
     N'The data source did not return rows within {timeoutSeconds} s, so the stream preview or check was not completed. Try again later or narrow the query. The source answers too slowly. If this repeats, ask the administrator to raise Integration:CatalogTimeoutSeconds in the settings of the ECR service above {timeoutSeconds} (60 at most) and to restart the service; if it is 60 already, only a faster answer of the source helps.'),
    (N'err.ECR-INT-0503.streamPreviewTimeout', N'ru',
     N'Источник данных не вернул строки за {timeoutSeconds} с, поэтому просмотр или проверка потока не выполнены. Повторите попытку позже или сузьте запрос.',
     N'Источник данных не вернул строки за {timeoutSeconds} с, поэтому просмотр или проверка потока не выполнены. Повторите попытку позже или сузьте запрос. Источник отвечает слишком медленно. Если это повторяется, попросите администратора увеличить Integration:CatalogTimeoutSeconds в настройках службы ECR: больше {timeoutSeconds}, но не больше 60, и перезапустить службу; если уже стоит 60, поможет только более быстрый ответ самого источника.'),
    (N'err.ECR-INT-0503.streamPreviewTimeout', N'kz',
     N'Деректер көзі жолдарды {timeoutSeconds} с ішінде қайтармады, сондықтан ағынды қарау немесе тексеру орындалмады. Кейінірек қайталап көріңіз немесе сұрауды тарылтыңыз.',
     N'Деректер көзі жолдарды {timeoutSeconds} с ішінде қайтармады, сондықтан ағынды қарау немесе тексеру орындалмады. Кейінірек қайталап көріңіз немесе сұрауды тарылтыңыз. Көз тым баяу жауап береді. Бұл қайталанса, әкімшіден ECR қызметінің баптауларында Integration:CatalogTimeoutSeconds мәнін {timeoutSeconds} санынан жоғары (ең көбі 60) арттыруды және қызметті қайта іске қосуды сұраңыз; мән қазірдің өзінде 60 болса, тек көздің өзі жылдамырақ жауап беруі көмектеседі.'),
    (N'err.ECR-INT-0503.piWebApiTimeout', N'en',
     N'PI Web API did not answer {path} within {attempts} attempts: request timed out.',
     N'PI Web API did not answer {path} within {attempts} attempts: request timed out. The server or the network to it is too slow: one attempt waits 30 s, and no setting changes that. Try again later. If this repeats, ask the administrator to check the load of the PI Web API server and the network to it. If a data collection fails this way, the administrator can also lower Collection:ChunkDays in the settings of the ECR service (1 at least), so that one request covers fewer days, and restart the service.'),
    (N'err.ECR-INT-0503.piWebApiTimeout', N'ru',
     N'PI Web API не ответил на {path} (попыток: {attempts}): истекло время ожидания запроса.',
     N'PI Web API не ответил на {path} (попыток: {attempts}): истекло время ожидания запроса. Сервер или сеть до него слишком медленные: одна попытка ждёт 30 с, и настройкой это не меняется. Повторите попытку позже. Если это повторяется, попросите администратора проверить нагрузку сервера PI Web API и сеть до него. Если так обрывается сбор данных, администратор может ещё уменьшить Collection:ChunkDays в настройках службы ECR (не меньше 1), чтобы один запрос охватывал меньше дней, и перезапустить службу.'),
    (N'err.ECR-INT-0503.piWebApiTimeout', N'kz',
     N'PI Web API {path} сұрауына {attempts} әрекет ішінде жауап бермеді: сұраудың күту уақыты өтіп кетті.',
     N'PI Web API {path} сұрауына {attempts} әрекет ішінде жауап бермеді: сұраудың күту уақыты өтіп кетті. Сервер немесе оған дейінгі желі тым баяу: бір әрекет 30 с күтеді, оны баптаумен өзгертуге болмайды. Кейінірек қайталап көріңіз. Бұл қайталанса, әкімшіден PI Web API серверінің жүктемесін және оған дейінгі желіні тексеруді сұраңыз. Деректерді жинау осылай үзілсе, әкімші ECR қызметінің баптауларында Collection:ChunkDays мәнін азайтып (кемінде 1), бір сұрау азырақ күнді қамтитындай етіп, қызметті қайта іске қоса алады.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- INT:source-timeout-next-step ── кінець секції ──
