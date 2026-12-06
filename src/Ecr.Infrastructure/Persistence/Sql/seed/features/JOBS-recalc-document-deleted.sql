-- JOBS:recalc-document-deleted ── Перерахунок видаленого документа (C-02a, `RecalculationJob.DocumentDeletedKey`) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.recalcDocumentDeleted', N'en', N'Nothing to recalculate: the document was deleted before the job ran.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.recalcDocumentDeleted', N'ru', N'Пересчитывать нечего: документ был удалён до выполнения задачи.'),
    (N'jobs.recalcDocumentDeleted', N'kz', N'Қайта есептейтін ештеңе жоқ: құжат тапсырма орындалғанға дейін жойылған.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- JOBS:recalc-document-deleted ── кінець секції ──
