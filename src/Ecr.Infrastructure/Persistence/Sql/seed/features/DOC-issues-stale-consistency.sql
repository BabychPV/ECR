-- DOC-issues-stale-consistency ── ru/kz: Issues — причина «результати застаріли» окремим текстом (P-1204-VALIDATION-ISSUES-IDEAL) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'inspector.issues.why.staleResults', N'ru', N'Входные данные изменены после последнего расчёта; пересчитайте, чтобы обновить результаты, иначе лист не подать.'),
    (N'inspector.issues.why.staleResults', N'kz', N'Кіріс деректері соңғы есептеуден кейін өзгерген; нәтижені жаңарту үшін қайта есептеңіз, әйтпесе парақты тапсыру мүмкін емес.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- DOC-issues-stale-consistency ── кінець секції ──
-- DOC-issues-stale-consistency ── en: Issues — причина «результати застаріли» ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'inspector.issues.why.staleResults', N'en', N'Inputs changed after the last calculation; recalculate to refresh the results, otherwise the sheet cannot be submitted.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- DOC-issues-stale-consistency ── кінець секції ──
