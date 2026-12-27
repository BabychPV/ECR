-- D-6 ── ru/kz: рішення (Approve / Reject / Return for edits / Recall) над місяцем річного аркуша; власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'workflow.approvePeriod', N'ru', N'Утвердить: {period}'),
    (N'workflow.rejectPeriod', N'ru', N'Вернуть в работу: {period}'),
    (N'workflow.reopenPeriod', N'ru', N'Переоткрыть для правок: {period}'),
    (N'workflow.recallPeriod', N'ru', N'Отозвать подачу: {period}'),
    (N'workflow.approvePeriodTitle', N'ru', N'Утвердить {period}?'),
    (N'workflow.rejectPeriodTitle', N'ru', N'Вернуть {period} в работу'),
    (N'workflow.reopenPeriodTitle', N'ru', N'Переоткрыть {period} для правок'),
    (N'workflow.recallPeriodTitle', N'ru', N'Отозвать подачу за {period}'),
    (N'workflow.approvePeriod', N'kz', N'Бекіту: {period}'),
    (N'workflow.rejectPeriod', N'kz', N'Жұмысқа қайтару: {period}'),
    (N'workflow.reopenPeriod', N'kz', N'Түзету үшін қайта ашу: {period}'),
    (N'workflow.recallPeriod', N'kz', N'Тапсыруды кері алу: {period}'),
    (N'workflow.approvePeriodTitle', N'kz', N'{period} бекіту керек пе?'),
    (N'workflow.rejectPeriodTitle', N'kz', N'{period} жұмысқа қайтару'),
    (N'workflow.reopenPeriodTitle', N'kz', N'{period} түзету үшін қайта ашу'),
    (N'workflow.recallPeriodTitle', N'kz', N'{period} үшін тапсыруды кері алу'),
    (N'grid.monthMakeDecision', N'ru', N'{status} — сделать {period} месяцем решения'),
    (N'grid.monthMakeDecision', N'kz', N'{status} — {period} шешім айы ету'),
    (N'grid.monthMakeReturn', N'ru', N'{status} — сделать {period} месяцем возврата в работу'),
    (N'grid.monthMakeReturn', N'kz', N'{status} — {period} жұмысқа қайтару айы ету'),
    (N'workflow.submitSourceNotApproved', N'ru', N'{period} пока нельзя отправить: период документа-источника {source} не утверждён (см. «Проблемы расчёта»).'),
    (N'workflow.submitSourceNotApproved', N'kz', N'{period} әзірге жіберу мүмкін емес: бастапқы құжаттың {source} кезеңі бекітілмеген («Есептеу мәселелері» бөлімін қараңыз).'),
    (N'workflow.approveSourceNotApproved', N'ru', N'{period} нельзя утвердить, пока не утверждён период документа-источника {source} (см. «Проблемы расчёта»).'),
    (N'workflow.approveSourceNotApproved', N'kz', N'Бастапқы құжаттың {source} кезеңі бекітілмейінше {period} бекіту мүмкін емес («Есептеу мәселелері» бөлімін қараңыз).'),
    (N'workflow.rejectClosedPeriodNote', N'ru', N'Период {period} закрыт: после возврата его нужно переоткрыть (Period.Reopen), иначе автор не сможет исправить и снова отправить данные.'),
    (N'workflow.rejectClosedPeriodNote', N'kz', N'{period} кезеңі жабық: қайтарғаннан кейін оны қайта ашу керек (Period.Reopen), әйтпесе автор деректерді түзетіп, қайта жібере алмайды.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- D-6 ── кінець секції ──
-- D-6 ── en: рішення над місяцем річного аркуша (кнопка називає місяць, який вирішить, як «Submit: <місяць>») ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'workflow.approvePeriod', N'en', N'Approve: {period}', 1),
    (N'workflow.rejectPeriod', N'en', N'Return for edits: {period}', 1),
    (N'workflow.reopenPeriod', N'en', N'Reopen for edits: {period}', 1),
    (N'workflow.recallPeriod', N'en', N'Recall submission: {period}', 1),
    (N'workflow.approvePeriodTitle', N'en', N'Approve {period}?', 1),
    (N'workflow.rejectPeriodTitle', N'en', N'Return {period} for edits', 1),
    (N'workflow.reopenPeriodTitle', N'en', N'Reopen {period} for edits', 1),
    (N'workflow.recallPeriodTitle', N'en', N'Recall the submission for {period}', 1),
    (N'grid.monthMakeDecision', N'en', N'{status} — make {period} the decision month', 1),
    (N'grid.monthMakeReturn', N'en', N'{status} — make {period} the month to return for edits', 1),
    (N'workflow.submitSourceNotApproved', N'en', N'{period} can''t be submitted yet: the source document period {source} isn''t approved (see Calculation issues).', 1),
    (N'workflow.approveSourceNotApproved', N'en', N'{period} cannot be approved until the source document period {source} is approved (see Calculation issues).', 1),
    (N'workflow.rejectClosedPeriodNote', N'en', N'{period} is closed: after rejection the period must be reopened (Period.Reopen) before the author can edit and resubmit.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- D-6 ── кінець секції ──
