-- QUEUE:refused-months -- fx-closed-month-reason-in-job: the summary of a recalculation names the months it skipped, and why (en)
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.recalcMonthsClosed',       N'en', N'Document "{document}", not recalculated because they are closed and the project window has ended: {months}. These periods keep their previous numbers. To recalculate them, extend the project window or reopen the periods, then recalculate the document.', 1),
    (N'jobs.recalcMonthsClosedMore',   N'en', N'Document "{document}", not recalculated because they are closed and the project window has ended: {months}. These periods keep their previous numbers. To recalculate them, extend the project window or reopen the periods, then recalculate the document. {message}', 1),
    (N'jobs.recalcMonthsApproved',     N'en', N'Document "{document}", not recalculated because they are approved: {months}. These periods keep their previous numbers. To recalculate them, reopen their sheets for edits, then recalculate the document.', 1),
    (N'jobs.recalcMonthsApprovedMore', N'en', N'Document "{document}", not recalculated because they are approved: {months}. These periods keep their previous numbers. To recalculate them, reopen their sheets for edits, then recalculate the document. {message}', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- QUEUE:refused-months -- ru/kz
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.recalcMonthsClosed', N'ru', N'Документ «{document}», не пересчитаны, так как закрыты, а окно проекта закончилось: {months}. Эти периоды сохранили прежние числа. Чтобы пересчитать их, продлите окно проекта или откройте периоды повторно, затем пересчитайте документ.'),
    (N'jobs.recalcMonthsClosed', N'kz', N'«{document}» құжаты, кезеңдер жабық және жоба терезесі аяқталғандықтан қайта есептелмеді: {months}. Бұл кезеңдер бұрынғы сандарын сақтады. Оларды қайта есептеу үшін жоба терезесін ұзартыңыз немесе кезеңдерді қайта ашыңыз, содан кейін құжатты қайта есептеңіз.'),
    (N'jobs.recalcMonthsClosedMore', N'ru', N'Документ «{document}», не пересчитаны, так как закрыты, а окно проекта закончилось: {months}. Эти периоды сохранили прежние числа. Чтобы пересчитать их, продлите окно проекта или откройте периоды повторно, затем пересчитайте документ. {message}'),
    (N'jobs.recalcMonthsClosedMore', N'kz', N'«{document}» құжаты, кезеңдер жабық және жоба терезесі аяқталғандықтан қайта есептелмеді: {months}. Бұл кезеңдер бұрынғы сандарын сақтады. Оларды қайта есептеу үшін жоба терезесін ұзартыңыз немесе кезеңдерді қайта ашыңыз, содан кейін құжатты қайта есептеңіз. {message}'),
    (N'jobs.recalcMonthsApproved', N'ru', N'Документ «{document}», не пересчитаны, так как утверждены: {months}. Эти периоды сохранили прежние числа. Чтобы пересчитать их, переоткройте листы для правок и затем пересчитайте документ.'),
    (N'jobs.recalcMonthsApproved', N'kz', N'«{document}» құжаты, бекітілгендіктен қайта есептелмеді: {months}. Бұл кезеңдер бұрынғы сандарын сақтады. Оларды қайта есептеу үшін парақтарын түзету үшін қайта ашып, содан кейін құжатты қайта есептеңіз.'),
    (N'jobs.recalcMonthsApprovedMore', N'ru', N'Документ «{document}», не пересчитаны, так как утверждены: {months}. Эти периоды сохранили прежние числа. Чтобы пересчитать их, переоткройте листы для правок и затем пересчитайте документ. {message}'),
    (N'jobs.recalcMonthsApprovedMore', N'kz', N'«{document}» құжаты, бекітілгендіктен қайта есептелмеді: {months}. Бұл кезеңдер бұрынғы сандарын сақтады. Оларды қайта есептеу үшін парақтарын түзету үшін қайта ашып, содан кейін құжатты қайта есептеңіз. {message}')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO

-- J17 -- the word "period": a project has months, quarters or years.
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'jobs.recalcMonthsClosed', N'en', N'Document "{document}", not recalculated because they are closed and the project window has ended: {months}. These months keep their previous numbers. To recalculate them, extend the project window or reopen the months, then recalculate the document.',
     N'Document "{document}", not recalculated because they are closed and the project window has ended: {months}. These periods keep their previous numbers. To recalculate them, extend the project window or reopen the periods, then recalculate the document.'),
    (N'jobs.recalcMonthsClosedMore', N'en', N'Document "{document}", not recalculated because they are closed and the project window has ended: {months}. These months keep their previous numbers. To recalculate them, extend the project window or reopen the months, then recalculate the document. {message}',
     N'Document "{document}", not recalculated because they are closed and the project window has ended: {months}. These periods keep their previous numbers. To recalculate them, extend the project window or reopen the periods, then recalculate the document. {message}'),
    (N'jobs.recalcMonthsApproved', N'en', N'Document "{document}", not recalculated because they are approved: {months}. These months keep their previous numbers. To recalculate them, reopen their sheets for edits, then recalculate the document.',
     N'Document "{document}", not recalculated because they are approved: {months}. These periods keep their previous numbers. To recalculate them, reopen their sheets for edits, then recalculate the document.'),
    (N'jobs.recalcMonthsApprovedMore', N'en', N'Document "{document}", not recalculated because they are approved: {months}. These months keep their previous numbers. To recalculate them, reopen their sheets for edits, then recalculate the document. {message}',
     N'Document "{document}", not recalculated because they are approved: {months}. These periods keep their previous numbers. To recalculate them, reopen their sheets for edits, then recalculate the document. {message}'),
    (N'jobs.recalcMonthsClosed', N'ru', N'Документ «{document}», не пересчитаны, так как закрыты, а окно проекта закончилось: {months}. Эти месяцы сохранили прежние числа. Чтобы пересчитать их, продлите окно проекта или откройте месяцы повторно, затем пересчитайте документ.',
     N'Документ «{document}», не пересчитаны, так как закрыты, а окно проекта закончилось: {months}. Эти периоды сохранили прежние числа. Чтобы пересчитать их, продлите окно проекта или откройте периоды повторно, затем пересчитайте документ.'),
    (N'jobs.recalcMonthsClosed', N'kz', N'«{document}» құжаты, айлар жабық және жоба терезесі аяқталғандықтан қайта есептелмеді: {months}. Бұл айлар бұрынғы сандарын сақтады. Оларды қайта есептеу үшін жоба терезесін ұзартыңыз немесе айларды қайта ашыңыз, содан кейін құжатты қайта есептеңіз.',
     N'«{document}» құжаты, кезеңдер жабық және жоба терезесі аяқталғандықтан қайта есептелмеді: {months}. Бұл кезеңдер бұрынғы сандарын сақтады. Оларды қайта есептеу үшін жоба терезесін ұзартыңыз немесе кезеңдерді қайта ашыңыз, содан кейін құжатты қайта есептеңіз.'),
    (N'jobs.recalcMonthsClosedMore', N'ru', N'Документ «{document}», не пересчитаны, так как закрыты, а окно проекта закончилось: {months}. Эти месяцы сохранили прежние числа. Чтобы пересчитать их, продлите окно проекта или откройте месяцы повторно, затем пересчитайте документ. {message}',
     N'Документ «{document}», не пересчитаны, так как закрыты, а окно проекта закончилось: {months}. Эти периоды сохранили прежние числа. Чтобы пересчитать их, продлите окно проекта или откройте периоды повторно, затем пересчитайте документ. {message}'),
    (N'jobs.recalcMonthsClosedMore', N'kz', N'«{document}» құжаты, айлар жабық және жоба терезесі аяқталғандықтан қайта есептелмеді: {months}. Бұл айлар бұрынғы сандарын сақтады. Оларды қайта есептеу үшін жоба терезесін ұзартыңыз немесе айларды қайта ашыңыз, содан кейін құжатты қайта есептеңіз. {message}',
     N'«{document}» құжаты, кезеңдер жабық және жоба терезесі аяқталғандықтан қайта есептелмеді: {months}. Бұл кезеңдер бұрынғы сандарын сақтады. Оларды қайта есептеу үшін жоба терезесін ұзартыңыз немесе кезеңдерді қайта ашыңыз, содан кейін құжатты қайта есептеңіз. {message}'),
    (N'jobs.recalcMonthsApproved', N'ru', N'Документ «{document}», не пересчитаны, так как утверждены: {months}. Эти месяцы сохранили прежние числа. Чтобы пересчитать их, переоткройте листы для правок и затем пересчитайте документ.',
     N'Документ «{document}», не пересчитаны, так как утверждены: {months}. Эти периоды сохранили прежние числа. Чтобы пересчитать их, переоткройте листы для правок и затем пересчитайте документ.'),
    (N'jobs.recalcMonthsApproved', N'kz', N'«{document}» құжаты, бекітілгендіктен қайта есептелмеді: {months}. Бұл айлар бұрынғы сандарын сақтады. Оларды қайта есептеу үшін парақтарын түзету үшін қайта ашып, содан кейін құжатты қайта есептеңіз.',
     N'«{document}» құжаты, бекітілгендіктен қайта есептелмеді: {months}. Бұл кезеңдер бұрынғы сандарын сақтады. Оларды қайта есептеу үшін парақтарын түзету үшін қайта ашып, содан кейін құжатты қайта есептеңіз.'),
    (N'jobs.recalcMonthsApprovedMore', N'ru', N'Документ «{document}», не пересчитаны, так как утверждены: {months}. Эти месяцы сохранили прежние числа. Чтобы пересчитать их, переоткройте листы для правок и затем пересчитайте документ. {message}',
     N'Документ «{document}», не пересчитаны, так как утверждены: {months}. Эти периоды сохранили прежние числа. Чтобы пересчитать их, переоткройте листы для правок и затем пересчитайте документ. {message}'),
    (N'jobs.recalcMonthsApprovedMore', N'kz', N'«{document}» құжаты, бекітілгендіктен қайта есептелмеді: {months}. Бұл айлар бұрынғы сандарын сақтады. Оларды қайта есептеу үшін парақтарын түзету үшін қайта ашып, содан кейін құжатты қайта есептеңіз. {message}',
     N'«{document}» құжаты, бекітілгендіктен қайта есептелмеді: {months}. Бұл кезеңдер бұрынғы сандарын сақтады. Оларды қайта есептеу үшін парақтарын түзету үшін қайта ашып, содан кейін құжатты қайта есептеңіз. {message}')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
