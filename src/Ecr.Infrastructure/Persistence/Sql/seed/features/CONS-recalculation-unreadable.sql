-- CONS:recalculation-unreadable ── ru/kz: the nightly check names a stored recalculation that cannot be read ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'consistency.rule.RECALCULATION_UNREADABLE', N'ru', N'Сохранённый пересчёт, который не читается'),
    (N'consistency.rule.RECALCULATION_UNREADABLE', N'kz', N'Оқылмайтын сақталған қайта есептеу'),
    (N'consistency.finding.RECALCULATION_UNREADABLE', N'ru', N'Сохранённый пересчёт (запись {intentId}, «{key}») не читается, поэтому он не выполнен и числа документов, которых он касается, могут быть старыми. Пересчитайте документы, названные в записи, а если их не видно, все документы проекта, и передайте номер записи и журнал службы разработчикам.'),
    (N'consistency.finding.RECALCULATION_UNREADABLE', N'kz', N'Сақталған қайта есептеу ({intentId} жазбасы, «{key}») оқылмайды, сондықтан ол орындалмады және оған қатысты құжаттардың сандары ескі болуы мүмкін. Жазбада аталған құжаттарды, олар көрінбесе, жобаның барлық құжаттарын қайта есептеңіз және жазба нөмірі мен қызмет журналын әзірлеушілерге беріңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CONS:recalculation-unreadable ── кінець секції ──

-- CONS:recalculation-unreadable ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'consistency.rule.RECALCULATION_UNREADABLE', N'en', N'Stored recalculation that cannot be read', 1),
    (N'consistency.finding.RECALCULATION_UNREADABLE', N'en', N'A stored recalculation (record {intentId}, "{key}") cannot be read, so it was not done and the numbers of the documents it concerns may be old. Recalculate the documents named in the record, or all documents of the project if none can be seen there, and give the number of the record and the service log to the developers.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CONS:recalculation-unreadable ── кінець секції ──
