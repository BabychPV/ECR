-- DOC-migrate-cut-lists ── ru/kz ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'documents.migrateMoreSheets', N'ru', N'Ещё листов не показано здесь: {count}. Верните в работу показанные и повторите проверку: тогда список покажет следующие.'),
    (N'documents.migrateMoreSheets', N'kz', N'Мұнда көрсетілмеген тағы парақтар: {count}. Көрсетілгендерін жұмысқа қайтарып, тексеруді қайталаңыз: сонда тізім келесілерін көрсетеді.'),
    (N'documents.migrateMoreItemsUnknown', N'ru', N'Различий больше, чем помещается в этот список. Первыми идут те, от которых зависит перенос: устраните их и повторите проверку, чтобы увидеть следующие.'),
    (N'documents.migrateMoreItemsUnknown', N'kz', N'Айырмашылықтар бұл тізімге сыйғаннан көп. Көшіруге әсер ететіндері бірінші тұр: оларды шешіп, келесілерін көру үшін тексеруді қайталаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- DOC-migrate-cut-lists ── end of section ──
-- DOC-migrate-cut-lists ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'documents.migrateMoreSheets', N'en', N'More sheets not listed here: {count}. Return the listed ones to work and check again: the list then shows the next ones.', 1),
    (N'documents.migrateMoreItemsUnknown', N'en', N'There are more differences than this list can hold. Those that decide about the move come first: resolve them and check again to see the next ones.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- DOC-migrate-cut-lists ── end of section ──
