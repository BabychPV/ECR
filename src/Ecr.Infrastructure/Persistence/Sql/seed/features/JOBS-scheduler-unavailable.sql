-- JOBS:scheduler-unavailable ── ru/kz: стан задачі, коли планувальник не піднято; власна порція ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.schedulerUnavailable', N'ru', N'Фоновые задачи ещё не настроены: планировщик не запущен (D-09). Операции нужна очередь, поэтому она недоступна.'),
    (N'jobs.schedulerUnavailable', N'kz', N'Фондық тапсырмалар әлі бапталмаған: жоспарлаушы іске қосылмаған (D-09). Операцияға кезек қажет, сондықтан ол қолжетімсіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- JOBS:scheduler-unavailable ── кінець секції ──
-- JOBS:scheduler-unavailable ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.schedulerUnavailable', N'en', N'Background jobs are not configured yet: the scheduler is not started (D-09). The operation needs the queue and is unavailable.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- JOBS:scheduler-unavailable ── кінець секції ──
