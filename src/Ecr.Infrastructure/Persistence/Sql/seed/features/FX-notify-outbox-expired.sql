-- FX-notify-outbox-expired ── ru/kz: причина кінцевого стану листа черги (конверт + ключ); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'notify.delivery.expired', N'ru', N'Письмо не доставлено за отведённый срок: транспорт не настроен или адресатов нет.'),
    (N'notify.delivery.expired', N'kz', N'Хат белгіленген мерзімде жеткізілмеді: тасымалдау бапталмаған немесе алушылар жоқ.'),
    (N'jobs.kind.outboxRetry', N'ru', N'Повторная отправка уведомлений'),
    (N'jobs.kind.outboxRetry', N'kz', N'Хабарламаларды қайта жіберу')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- FX-notify-outbox-expired ── кінець секції ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'notify.delivery.expired', N'en', N'The letter was not delivered in time: the transport is not configured or there are no recipients.', 1),
    (N'jobs.kind.outboxRetry', N'en', N'Notification retry', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
