-- DOC-header-redesign ── ru/kz: шапка документа за макетом v5 (місяць і стан, смужка 12 місяців, «Next step»); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'document.strip.label', N'ru', N'Месяцы {year}'),
    (N'document.strip.label', N'kz', N'{year} жылдың айлары')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- DOC-header-redesign ── кінець секції ──
-- DOC-header-redesign ── en: шапка документа за макетом v5; ru/kz — порцією DOC-header-redesign вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'document.strip.label', N'en', N'Months of {year}', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- DOC-header-redesign ── кінець секції ──
-- DOC-header-redesign ── змінені тексти наявних ключів (макет v5: «Reject» → «Return for edits», «Return for edits» → «Reopen
-- for edits», стан «Rejected» → «Returned», «Sheet:» → «This sheet:»). Нові бази беруть нове значення з базових файлів
-- (CATALOG-en-base.sql, D6-decide-month.sql, COLL-uidochead.sql); епілог оновлює наявні бази, лише поки там стоїть САМЕ старе
-- значення (правку адміністратора з /admin/ui-strings не затирає). ru/kz дій уже казали «повернути в роботу» / «переоткрыть». ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'workflow.reject', N'en', N'Reject', N'Return for edits'),
    (N'workflow.reopen', N'en', N'Return for edits', N'Reopen for edits'),
    (N'workflow.rejectTitle', N'en', N'Reject the sheet', N'Return the sheet for edits'),
    (N'workflow.reopenTitle', N'en', N'Return the sheet for edits', N'Reopen the sheet for edits'),
    (N'workflow.rejectPeriod', N'en', N'Reject: {period}', N'Return for edits: {period}'),
    (N'workflow.reopenPeriod', N'en', N'Return for edits: {period}', N'Reopen for edits: {period}'),
    (N'workflow.rejectPeriodTitle', N'en', N'Reject {period}', N'Return {period} for edits'),
    (N'workflow.reopenPeriodTitle', N'en', N'Return {period} for edits', N'Reopen {period} for edits'),
    (N'status.sheet.Rejected', N'en', N'Rejected', N'Returned'),
    (N'document.sheetStateLabel', N'en', N'Sheet:', N'This sheet:'),
    (N'document.sheetStateLabel', N'ru', N'Лист:', N'Этот лист:'),
    (N'document.sheetStateLabel', N'kz', N'Парақ:', N'Осы парақ:')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- DOC-header-redesign ── кінець секції ──
-- DOC-header-redesign ── прибрані ключі: меню «Month: …» панелі дій замінила смужка місяців (підпис і заголовок меню) ──
INSERT INTO #UiRemoved ([Key], Lang, OldVal)
SELECT v.[Key], v.Lang, v.OldVal
  FROM (VALUES
    (N'document.actionMonth.label', N'en', N'Period'),
    (N'document.actionMonth.label', N'ru', N'Период'),
    (N'document.actionMonth.label', N'kz', N'Кезең'),
    (N'document.actionMonth.choose', N'en', N'Choose the period to act on'),
    (N'document.actionMonth.choose', N'ru', N'Выберите период, над которым выполняются действия'),
    (N'document.actionMonth.choose', N'kz', N'Әрекеттер орындалатын кезеңді таңдаңыз')
       ) AS v ([Key], Lang, OldVal)
OPTION (RECOMPILE);
GO
-- DOC-header-redesign ── кінець секції ──
