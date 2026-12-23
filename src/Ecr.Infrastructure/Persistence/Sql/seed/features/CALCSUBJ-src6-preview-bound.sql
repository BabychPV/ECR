-- CALCSUBJ:src6-preview-bound ── ru/kz: стеля й межа перегляду/перевірки потоку розрахунку (аудит джерел SRC-6); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-INT-0503.streamPreviewBusy', N'ru', N'Сейчас выполняется слишком много чтений источников данных (в том числе ваших). Подождите завершения предыдущих просмотров и повторите попытку.'),
    (N'err.ECR-INT-0503.streamPreviewBusy', N'kz', N'Қазір деректер көздерінен тым көп оқу орындалуда (соның ішінде сіздікі). Алдыңғы қараулардың аяқталуын күтіп, қайталап көріңіз.'),
    (N'err.ECR-INT-0503.streamPreviewTimeout', N'ru', N'Источник данных не вернул строки за {timeoutSeconds} с, поэтому просмотр или проверка потока не выполнены. Повторите попытку позже или сузьте запрос. Источник отвечает слишком медленно. Если это повторяется, попросите администратора увеличить Integration:CatalogTimeoutSeconds в настройках службы ECR: больше {timeoutSeconds}, но не больше 60, и перезапустить службу; если уже стоит 60, поможет только более быстрый ответ самого источника.'),
    (N'err.ECR-INT-0503.streamPreviewTimeout', N'kz', N'Деректер көзі жолдарды {timeoutSeconds} с ішінде қайтармады, сондықтан ағынды қарау немесе тексеру орындалмады. Кейінірек қайталап көріңіз немесе сұрауды тарылтыңыз. Көз тым баяу жауап береді. Бұл қайталанса, әкімшіден ECR қызметінің баптауларында Integration:CatalogTimeoutSeconds мәнін {timeoutSeconds} санынан жоғары (ең көбі 60) арттыруды және қызметті қайта іске қосуды сұраңыз; мән қазірдің өзінде 60 болса, тек көздің өзі жылдамырақ жауап беруі көмектеседі.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:src6-preview-bound ── кінець секції ──
-- CALCSUBJ:src6-preview-bound ── en: стеля й межа перегляду/перевірки потоку розрахунку (SRC-6); ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-INT-0503.streamPreviewBusy', N'en', N'Too many data source reads are running right now (including yours). Wait for earlier previews to finish and try again.', 1),
    (N'err.ECR-INT-0503.streamPreviewTimeout', N'en', N'The data source did not return rows within {timeoutSeconds} s, so the stream preview or check was not completed. Try again later or narrow the query. The source answers too slowly. If this repeats, ask the administrator to raise Integration:CatalogTimeoutSeconds in the settings of the ECR service above {timeoutSeconds} (60 at most) and to restart the service; if it is 60 already, only a faster answer of the source helps.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:src6-preview-bound ── кінець секції ──
