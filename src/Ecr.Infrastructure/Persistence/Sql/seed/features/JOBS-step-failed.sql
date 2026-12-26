-- JOBS:step-failed -- F131: the step of one month failed, the other months go on in a new job: what, why and what to do.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.stepFailed.continues', N'en', N'The recalculation of {period} failed. The other months ({periods}) are calculated by a new job: {job}. Remove the cause, then recalculate {period}. Cause: {message}', 1),
    (N'jobs.stepFailed.notQueued', N'en', N'The recalculation of {period} failed, and the other months ({periods}) could not be put in the queue again. Remove the cause, then recalculate {period} and these months. Cause: {message}', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.stepFailed.continues', N'ru', N'Не удалось пересчитать месяц: {period}. Остальные месяцы ({periods}) рассчитывает новое задание: {job}. Устраните причину и пересчитайте этот месяц. Причина: {message}'),
    (N'jobs.stepFailed.continues', N'kz', N'Айды қайта есептеу мүмкін болмады: {period}. Қалған айларды ({periods}) жаңа тапсырма есептейді: {job}. Себебін жойып, осы айды қайта есептеңіз. Себебі: {message}'),
    (N'jobs.stepFailed.notQueued', N'ru', N'Не удалось пересчитать месяц: {period}, а остальные месяцы ({periods}) не удалось снова поставить в очередь. Устраните причину и пересчитайте этот месяц и остальные. Причина: {message}'),
    (N'jobs.stepFailed.notQueued', N'kz', N'Айды қайта есептеу мүмкін болмады: {period}, ал қалған айларды ({periods}) кезекке қайта қою мүмкін болмады. Себебін жойып, осы айды және қалғандарын қайта есептеңіз. Себебі: {message}')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
