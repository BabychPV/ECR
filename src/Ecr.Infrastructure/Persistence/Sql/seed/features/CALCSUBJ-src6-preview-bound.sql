-- CALCSUBJ:src6-preview-bound ── ru/kz: стеля й межа перегляду/перевірки потоку розрахунку (аудит джерел SRC-6); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-INT-0503.streamPreviewBusy', N'ru', N'Сейчас выполняется слишком много чтений источников данных (в том числе ваших). Подождите завершения предыдущих просмотров и повторите попытку.'),
    (N'err.ECR-INT-0503.streamPreviewBusy', N'kz', N'Қазір деректер көздерінен тым көп оқу орындалуда (соның ішінде сіздікі). Алдыңғы қараулардың аяқталуын күтіп, қайталап көріңіз.'),
    (N'err.ECR-INT-0503.streamPreviewTimeout', N'ru', N'Источник данных не вернул строки за {timeoutSeconds} с, поэтому просмотр или проверка потока не выполнены. Повторите попытку позже или сузьте запрос.'),
    (N'err.ECR-INT-0503.streamPreviewTimeout', N'kz', N'Деректер көзі жолдарды {timeoutSeconds} с ішінде қайтармады, сондықтан ағынды қарау немесе тексеру орындалмады. Кейінірек қайталап көріңіз немесе сұрауды тарылтыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:src6-preview-bound ── кінець секції ──
-- CALCSUBJ:src6-preview-bound ── en: стеля й межа перегляду/перевірки потоку розрахунку (SRC-6); ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-INT-0503.streamPreviewBusy', N'en', N'Too many data source reads are running right now (including yours). Wait for earlier previews to finish and try again.', 1),
    (N'err.ECR-INT-0503.streamPreviewTimeout', N'en', N'The data source did not return rows within {timeoutSeconds} s, so the stream preview or check was not completed. Try again later or narrow the query.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:src6-preview-bound ── кінець секції ──
