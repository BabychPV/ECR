-- DOCUX:polish-undo-liverefresh ── doc-flow-ui-polish: пояснення вимкнених Undo/Redo (AC-5); нейтральний підпис оновлення листа без автора (AC-7) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.undoRedo.readOnly', N'ru', N'Отмена и повтор недоступны: лист только для чтения (подан, согласован или закрыт)'),
    (N'grid.undoRedo.readOnly', N'kz', N'Болдырмау мен қайталау қолжетімсіз: парақ тек оқуға арналған (жіберілген, келісілген немесе жабық)'),
    (N'grid.undo.empty', N'ru', N'Нечего отменять'),
    (N'grid.undo.empty', N'kz', N'Болдырмайтын әрекет жоқ'),
    (N'grid.redo.empty', N'ru', N'Нечего повторять'),
    (N'grid.redo.empty', N'kz', N'Қайталайтын әрекет жоқ')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.undoRedo.readOnly', N'en', N'Undo and Redo are unavailable: the sheet is read-only (submitted, approved or locked)', 1),
    (N'grid.undo.empty', N'en', N'Nothing to undo', 1),
    (N'grid.redo.empty', N'en', N'Nothing to redo', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- ✎ AC-7: автор невідомий — «іншим користувачем» було б вигадкою (власний «Add row» теж міг потрапити сюди); нове значення вже в COLL-ui-live-refresh.sql.
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'liveRefresh.updatedByOther', N'en', N'Updated by another user at {time}', N'Sheet updated at {time}'),
    (N'liveRefresh.updatedByOther', N'ru', N'Обновлено другим пользователем в {time}', N'Лист обновлён в {time}'),
    (N'liveRefresh.updatedByOther', N'kz', N'Басқа пайдаланушы {time} уақытта жаңартты', N'Парақ {time} уақытта жаңартылды'),
    (N'liveRefresh.updatedNoTime', N'en', N'This sheet was updated by another user', N'This sheet was updated'),
    (N'liveRefresh.updatedNoTime', N'ru', N'Этот лист обновил другой пользователь', N'Этот лист обновлён'),
    (N'liveRefresh.updatedNoTime', N'kz', N'Бұл парақты басқа пайдаланушы жаңартты', N'Бұл парақ жаңартылды')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- DOCUX:polish-undo-liverefresh ── кінець секції ──