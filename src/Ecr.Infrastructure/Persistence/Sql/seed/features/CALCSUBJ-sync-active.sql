-- CALCSUBJ:sync-active ── integ-pi-sync-b71 (AC-3): крок «Джерело» шторки потоку — синк у черзі / іде / стан не прочитано ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'extcalc.syncStatus.Queued', N'en', N'queued, starts shortly', 1),
    (N'extcalc.syncStatus.Running', N'en', N'running now', 1),
    (N'extcalc.syncStatus.Unknown', N'en', N'started, but its state could not be read; refresh the page', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'extcalc.syncStatus.Queued', N'ru', N'в очереди, скоро начнётся'),
    (N'extcalc.syncStatus.Queued', N'kz', N'кезекте, жақында басталады'),
    (N'extcalc.syncStatus.Running', N'ru', N'выполняется'),
    (N'extcalc.syncStatus.Running', N'kz', N'орындалуда'),
    (N'extcalc.syncStatus.Unknown', N'ru', N'запущена, но её состояние не прочитано; обновите страницу'),
    (N'extcalc.syncStatus.Unknown', N'kz', N'іске қосылды, бірақ күйі оқылмады; бетті жаңартыңыз')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:sync-active ── кінець секції ──
