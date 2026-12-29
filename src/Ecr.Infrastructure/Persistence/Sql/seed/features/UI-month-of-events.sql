-- UI:month-of-events ── ru/kz: a table of source events shows one month of the year, a file has all of them (F337) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'export.eventMonths.sheet', N'ru', N'События по месяцам'),
    (N'export.eventMonths.note', N'ru', N'На этом листе события всех месяцев года. Месяц без событий и месяц, который вам недоступен, не показаны. Изменения на этом листе не загружаются.'),
    (N'grid.monthTable.hint', N'ru', N'В таблице события одного месяца. Чтобы увидеть другой месяц, выберите его над таблицей.'),
    (N'export.eventMonths.sheet', N'kz', N'Оқиғалар айлар бойынша'),
    (N'export.eventMonths.note', N'kz', N'Бұл парақта жылдың барлық айларының оқиғалары бар. Оқиғасыз ай және сізге қолжетімсіз ай көрсетілмейді. Бұл парақтағы өзгерістер жүктелмейді.'),
    (N'grid.monthTable.hint', N'kz', N'Кестеде бір айдың оқиғалары көрсетілген. Басқа айды көру үшін оны кестенің үстінен таңдаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- UI:month-of-events ── кінець секції ──

-- UI:month-of-events ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'export.eventMonths.sheet', N'en', N'Events by month', 1),
    (N'export.eventMonths.note', N'en', N'This sheet shows the events of all months of the year. A month without events, or one you cannot open, is not listed. Changes on this sheet are not imported.', 1),
    (N'grid.monthTable.hint', N'en', N'This table shows the events of one month. To see another month, choose it above the table.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- UI:month-of-events ── кінець секції ──
