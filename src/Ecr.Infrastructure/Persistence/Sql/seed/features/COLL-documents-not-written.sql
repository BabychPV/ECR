-- COLL:documents-not-written ── ru/kz: collected values that could not be written into some documents ──
-- kz is a working translation, to be checked by the terminologist.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'coverageEvents.documentsNotWritten', N'ru', N'Собранные значения не записаны в документы: {documents} (всего {count}, код {code}). Остальные документы записаны. Следующий запуск попробует снова.'),
    (N'coverageEvents.documentsNotWritten', N'kz', N'Жиналған мәндер мына құжаттарға жазылмады: {documents} (барлығы {count}, код {code}). Қалған құжаттар жазылды. Келесі іске қосу қайта көреді.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- COLL:documents-not-written ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'coverageEvents.documentsNotWritten', N'en', N'Collected values were not written into these documents: {documents} ({count} in all, code {code}). The other documents are written. The next run tries again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
