-- JOBS:archive-transfer-manual-run ── ✎ integ-archive-test-trigger: ручний запуск диригента перенесення (лише тестові стенди) ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-JOB-0409.archiveTransferRunning', N'en', N'The archive transfer is already running (maintenance window announced or paused, or the job is queued): wait until it finishes.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-JOB-0409.archiveTransferRunning', N'ru', N'Перенос в архив уже выполняется (окно обслуживания объявлено или пауза, либо задача в очереди): дождитесь его завершения.'),
    (N'err.ECR-JOB-0409.archiveTransferRunning', N'kz', N'Мұрағатқа көшіру орындалып жатыр (қызмет көрсету терезесі жарияланған немесе үзіліс, не тапсырма кезекте): аяқталуын күтіңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- JOBS:archive-transfer-manual-run ── кінець секції ──
