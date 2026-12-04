-- DOC-action-bar-month-first ── ru/kz: панель дій документа «спершу місяць, потім дії» (P-1204-ACTION-BAR-A); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'document.actionMonth.label', N'ru', N'Месяц'),
    (N'document.actionMonth.choose', N'ru', N'Выберите месяц, над которым выполняются действия'),
    (N'document.actionMonth.option', N'ru', N'{period} — {status}'),
    (N'document.actionMonth.label', N'kz', N'Ай'),
    (N'document.actionMonth.choose', N'kz', N'Әрекеттер орындалатын айды таңдаңыз'),
    (N'document.actionMonth.option', N'kz', N'{period} — {status}')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- DOC-action-bar-month-first ── кінець секції ──
-- DOC-action-bar-month-first ── en: вибір місяця в панелі дій (стан місяця — текстом) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'document.actionMonth.label', N'en', N'Month', 1),
    (N'document.actionMonth.choose', N'en', N'Choose the month to act on', 1),
    (N'document.actionMonth.option', N'en', N'{period} — {status}', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- DOC-action-bar-month-first ── кінець секції ──
