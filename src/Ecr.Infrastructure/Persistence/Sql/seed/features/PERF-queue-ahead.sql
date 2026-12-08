-- PERF:queue-ahead ── ru/kz: підказка чипа стану розрахунку, коли часу старту ще нема (картка perf-doc-cold-open, A-14):
-- скільки перерахунків попереду, замість голого «Ожидает завершения других пересчётов». Власна порція #I18N.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'calcStatus.queuedAhead', N'ru', N'Перед этим пересчётом в очереди: {count}. Время старта пока оценить нельзя.'),
    (N'calcStatus.queuedAhead', N'kz', N'Бұл қайта есептеуден бұрын кезекте: {count}. Басталу уақытын әзірге бағалау мүмкін емес.'),
    (N'calcStatus.queuedNext', N'ru', N'Следующий в очереди: начнётся, как только освободится место.'),
    (N'calcStatus.queuedNext', N'kz', N'Кезектегі келесі: орын босаған бойда басталады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PERF:queue-ahead ── кінець секції ──
-- PERF:queue-ahead ── en
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'calcStatus.queuedAhead', N'en', N'Recalculations ahead of this one: {count}. The start time cannot be estimated yet.', 1),
    (N'calcStatus.queuedNext', N'en', N'Next in line: starts as soon as a slot is free.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PERF:queue-ahead ── кінець секції ──
