-- HEALTH:manual-marks -- check `manualmarks` on /health/ready: manual values over formulas whose mark was not moved to the
-- month of the value at the start (`ManualMarksHealthCheck`).
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'health.check.manualmarks',  N'en', N'Manual values over formulas', 1),
    (N'health.manualmarks.ok',     N'en', N'Every manual value over a formula is protected from the recalculation.', 1),
    (N'health.manualmarks.failed', N'en', N'Manual values over formulas are not protected yet: {count}. No recalculation runs until they are, or it would overwrite them. See the service log for the cell list and the cause; once the cause is removed, the next recalculation protects them by itself. Run tools/diagnostics/override-marks-lost-values.sql to see what is left.', 1),
    (N'err.ECR-DOC-4091.manualMarksNotMoved', N'en', N'Recalculation is not possible right now: manual values over formulas are not protected yet. Nothing was changed. Try again in a minute; if this stays, tell the administrator (health page).', 1),
    (N'jobs.manualMarksNotMoved', N'en', N'Stopped: the recalculation waited {waited} because manual values over formulas are not protected yet; nothing was written. The health page shows how many are left, the service log the cause. Once the cause is removed, recalculate the document again.', 1)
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
    (N'health.manualmarks.failed', N'ru', N'Ручные значения вместо формул ещё не защищены: {count}. До этого пересчёты не выполняются, иначе они перезаписали бы эти значения. Список ячеек и причина - в журнале службы; когда причина устранена, следующий пересчёт защитит их сам. Что осталось, покажет tools/diagnostics/override-marks-lost-values.sql.'),
    (N'health.manualmarks.failed', N'kz', N'Формула орнындағы қолмен енгізілген мәндер әлі қорғалмаған: {count}. Оған дейін қайта есептеу орындалмайды, әйтпесе ол мәндерді өзгертер еді. Ұяшықтар тізімі мен себебі қызмет журналында; себебі жойылған соң, келесі қайта есептеу оларды өзі қорғайды. Не қалғанын tools/diagnostics/override-marks-lost-values.sql көрсетеді.'),
    (N'err.ECR-DOC-4091.manualMarksNotMoved', N'ru', N'Пересчёт сейчас невозможен: ручные значения вместо формул ещё не защищены. Ничего не изменено. Повторите через минуту; если не проходит, сообщите администратору (страница состояния).'),
    (N'err.ECR-DOC-4091.manualMarksNotMoved', N'kz', N'Қазір қайта есептеу мүмкін емес: формула орнындағы қолмен енгізілген мәндер әлі қорғалмаған. Ештеңе өзгерген жоқ. Бір минуттан кейін қайталаңыз; өтпесе, әкімшіге хабарлаңыз (күй беті).'),
    (N'jobs.manualMarksNotMoved', N'ru', N'Остановлено: пересчёт ждал {waited}, потому что ручные значения вместо формул ещё не защищены; ничего не записано. Сколько их осталось, показывает страница состояния, причина - в журнале службы. Когда причина устранена, пересчитайте документ снова.'),
    (N'jobs.manualMarksNotMoved', N'kz', N'Тоқтатылды: қайта есептеу {waited} күтті, себебі формула орнындағы қолмен енгізілген мәндер әлі қорғалмаған; ештеңе жазылған жоқ. Қаншасы қалғанын күй беті көрсетеді, себебі қызмет журналында. Себебі жойылған соң, құжатты қайта есептеңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- The texts of a base that already has the first version of this section.
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'health.manualmarks.failed', N'en', N'Manual values over formulas are not protected yet: {count}. The next recalculation may overwrite them. See the service log for the cell list and the cause, remove the cause and restart the service; run tools/diagnostics/override-marks-lost-values.sql to see what is left.', N'Manual values over formulas are not protected yet: {count}. No recalculation runs until they are, or it would overwrite them. See the service log for the cell list and the cause; once the cause is removed, the next recalculation protects them by itself. Run tools/diagnostics/override-marks-lost-values.sql to see what is left.'),
    (N'health.manualmarks.failed', N'ru', N'Ручные значения вместо формул ещё не защищены: {count}. Следующий пересчёт может их перезаписать. Список ячеек и причина - в журнале службы; устраните причину и перезапустите службу. Что осталось, покажет tools/diagnostics/override-marks-lost-values.sql.', N'Ручные значения вместо формул ещё не защищены: {count}. До этого пересчёты не выполняются, иначе они перезаписали бы эти значения. Список ячеек и причина - в журнале службы; когда причина устранена, следующий пересчёт защитит их сам. Что осталось, покажет tools/diagnostics/override-marks-lost-values.sql.'),
    (N'health.manualmarks.failed', N'kz', N'Формула орнындағы қолмен енгізілген мәндер әлі қорғалмаған: {count}. Келесі қайта есептеу оларды өзгертуі мүмкін. Ұяшықтар тізімі мен себебі қызмет журналында; себебін жойып, қызметті қайта іске қосыңыз. Не қалғанын tools/diagnostics/override-marks-lost-values.sql көрсетеді.', N'Формула орнындағы қолмен енгізілген мәндер әлі қорғалмаған: {count}. Оған дейін қайта есептеу орындалмайды, әйтпесе ол мәндерді өзгертер еді. Ұяшықтар тізімі мен себебі қызмет журналында; себебі жойылған соң, келесі қайта есептеу оларды өзі қорғайды. Не қалғанын tools/diagnostics/override-marks-lost-values.sql көрсетеді.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
