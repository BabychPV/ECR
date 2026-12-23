-- HEALTH:manual-marks -- check `manualmarks` on /health/ready: manual values over formulas whose mark was not moved to the
-- month of the value at the start (`ManualMarksHealthCheck`).
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'health.check.manualmarks',  N'en', N'Manual values over formulas', 1),
    (N'health.manualmarks.ok',     N'en', N'Every manual value over a formula is protected from the recalculation.', 1),
    (N'health.manualmarks.failed', N'en', N'Manual values over formulas are not protected yet: {count}. The next recalculation may overwrite them. See the service log for the cell list and the cause, remove the cause and restart the service; run tools/diagnostics/override-marks-lost-values.sql to see what is left.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'health.check.manualmarks',  N'ru', N'Ручные значения вместо формул'),
    (N'health.check.manualmarks',  N'kz', N'Формула орнындағы қолмен енгізілген мәндер'),
    (N'health.manualmarks.ok',     N'ru', N'Все ручные значения вместо формул защищены от пересчёта.'),
    (N'health.manualmarks.ok',     N'kz', N'Формула орнындағы барлық қолмен енгізілген мәндер қайта есептеуден қорғалған.'),
    (N'health.manualmarks.failed', N'ru', N'Ручные значения вместо формул ещё не защищены: {count}. Следующий пересчёт может их перезаписать. Список ячеек и причина - в журнале службы; устраните причину и перезапустите службу. Что осталось, покажет tools/diagnostics/override-marks-lost-values.sql.'),
    (N'health.manualmarks.failed', N'kz', N'Формула орнындағы қолмен енгізілген мәндер әлі қорғалмаған: {count}. Келесі қайта есептеу оларды өзгертуі мүмкін. Ұяшықтар тізімі мен себебі қызмет журналында; себебін жойып, қызметті қайта іске қосыңыз. Не қалғанын tools/diagnostics/override-marks-lost-values.sql көрсетеді.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
