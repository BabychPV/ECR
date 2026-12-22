-- QUEUE:refused-months -- fx-closed-month-reason-in-job: the summary of a recalculation names the months it skipped, and why (en)
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.recalcMonthsClosed',       N'en', N'Not recalculated because they are closed: {months}. These months keep their previous numbers.', 1),
    (N'jobs.recalcMonthsClosedMore',   N'en', N'Not recalculated because they are closed: {months}. These months keep their previous numbers. {message}', 1),
    (N'jobs.recalcMonthsApproved',     N'en', N'Not recalculated because they are approved: {months}. These months keep their previous numbers.', 1),
    (N'jobs.recalcMonthsApprovedMore', N'en', N'Not recalculated because they are approved: {months}. These months keep their previous numbers. {message}', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- QUEUE:refused-months -- ru/kz
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.recalcMonthsClosed', N'ru', N'Не пересчитаны, так как закрыты: {months}. Эти месяцы сохранили прежние числа.'),
    (N'jobs.recalcMonthsClosed', N'kz', N'Жабық болғандықтан қайта есептелмеді: {months}. Бұл айлар бұрынғы сандарын сақтады.'),
    (N'jobs.recalcMonthsClosedMore', N'ru', N'Не пересчитаны, так как закрыты: {months}. Эти месяцы сохранили прежние числа. {message}'),
    (N'jobs.recalcMonthsClosedMore', N'kz', N'Жабық болғандықтан қайта есептелмеді: {months}. Бұл айлар бұрынғы сандарын сақтады. {message}'),
    (N'jobs.recalcMonthsApproved', N'ru', N'Не пересчитаны, так как утверждены: {months}. Эти месяцы сохранили прежние числа.'),
    (N'jobs.recalcMonthsApproved', N'kz', N'Бекітілгендіктен қайта есептелмеді: {months}. Бұл айлар бұрынғы сандарын сақтады.'),
    (N'jobs.recalcMonthsApprovedMore', N'ru', N'Не пересчитаны, так как утверждены: {months}. Эти месяцы сохранили прежние числа. {message}'),
    (N'jobs.recalcMonthsApprovedMore', N'kz', N'Бекітілгендіктен қайта есептелмеді: {months}. Бұл айлар бұрынғы сандарын сақтады. {message}')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
