-- QUEUE:refused-months -- fx-closed-month-reason-in-job: the summary of a recalculation names the months it skipped, and why (en)
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.recalcMonthsClosed',       N'en', N'Document "{document}", not recalculated because they are closed: {months}. These months keep their previous numbers. To recalculate them, reopen the period, then recalculate the document.', 1),
    (N'jobs.recalcMonthsClosedMore',   N'en', N'Document "{document}", not recalculated because they are closed: {months}. These months keep their previous numbers. To recalculate them, reopen the period, then recalculate the document. {message}', 1),
    (N'jobs.recalcMonthsApproved',     N'en', N'Document "{document}", not recalculated because they are approved: {months}. These months keep their previous numbers. To recalculate them, reopen their sheets for edits, then recalculate the document.', 1),
    (N'jobs.recalcMonthsApprovedMore', N'en', N'Document "{document}", not recalculated because they are approved: {months}. These months keep their previous numbers. To recalculate them, reopen their sheets for edits, then recalculate the document. {message}', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- QUEUE:refused-months -- ru/kz
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.recalcMonthsClosed', N'ru', N'Документ «{document}», не пересчитаны, так как закрыты: {months}. Эти месяцы сохранили прежние числа. Чтобы пересчитать их, переоткройте период и затем пересчитайте документ.'),
    (N'jobs.recalcMonthsClosed', N'kz', N'«{document}» құжаты, жабық болғандықтан қайта есептелмеді: {months}. Бұл айлар бұрынғы сандарын сақтады. Оларды қайта есептеу үшін кезеңді қайта ашып, содан кейін құжатты қайта есептеңіз.'),
    (N'jobs.recalcMonthsClosedMore', N'ru', N'Документ «{document}», не пересчитаны, так как закрыты: {months}. Эти месяцы сохранили прежние числа. Чтобы пересчитать их, переоткройте период и затем пересчитайте документ. {message}'),
    (N'jobs.recalcMonthsClosedMore', N'kz', N'«{document}» құжаты, жабық болғандықтан қайта есептелмеді: {months}. Бұл айлар бұрынғы сандарын сақтады. Оларды қайта есептеу үшін кезеңді қайта ашып, содан кейін құжатты қайта есептеңіз. {message}'),
    (N'jobs.recalcMonthsApproved', N'ru', N'Документ «{document}», не пересчитаны, так как утверждены: {months}. Эти месяцы сохранили прежние числа. Чтобы пересчитать их, переоткройте листы для правок и затем пересчитайте документ.'),
    (N'jobs.recalcMonthsApproved', N'kz', N'«{document}» құжаты, бекітілгендіктен қайта есептелмеді: {months}. Бұл айлар бұрынғы сандарын сақтады. Оларды қайта есептеу үшін парақтарын түзету үшін қайта ашып, содан кейін құжатты қайта есептеңіз.'),
    (N'jobs.recalcMonthsApprovedMore', N'ru', N'Документ «{document}», не пересчитаны, так как утверждены: {months}. Эти месяцы сохранили прежние числа. Чтобы пересчитать их, переоткройте листы для правок и затем пересчитайте документ. {message}'),
    (N'jobs.recalcMonthsApprovedMore', N'kz', N'«{document}» құжаты, бекітілгендіктен қайта есептелмеді: {months}. Бұл айлар бұрынғы сандарын сақтады. Оларды қайта есептеу үшін парақтарын түзету үшін қайта ашып, содан кейін құжатты қайта есептеңіз. {message}')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
