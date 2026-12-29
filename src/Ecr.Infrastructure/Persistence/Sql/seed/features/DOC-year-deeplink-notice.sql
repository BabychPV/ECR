-- DOC:year-deeplink-notice ── ru/kz: посилання на місяць документа «рік» відкриває рік ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'document.yearLink.unavailable', N'ru', N'{month}: этот месяц на листе вам недоступен, показан другой. Месяц можно выбрать в полосе месяцев.'),
    (N'document.yearLink.unavailable', N'kz', N'{month}: парақта бұл ай сізге қолжетімсіз, басқа ай көрсетілді. Айды айлар жолағынан таңдауға болады.'),
    (N'document.yearLink.notice', N'ru', N'Документ ведётся по годам: открыт {year} год, сетка переходит к периоду {month}.'),
    (N'document.yearLink.notice', N'kz', N'Құжат жыл бойынша жүргізіледі: {year} жыл ашылды, тор {month} кезеңіне өтеді.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- DOC:year-deeplink-notice ── кінець секції ──
-- DOC:year-deeplink-notice ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'document.yearLink.unavailable', N'en', N'{month} is not available to you on this sheet, so another month is shown. Choose a month in the month strip.', 1),
    (N'document.yearLink.notice', N'en', N'This document is kept per year: year {year} is open, the grid jumps to {month}.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- DOC:year-deeplink-notice ── кінець секції ──
