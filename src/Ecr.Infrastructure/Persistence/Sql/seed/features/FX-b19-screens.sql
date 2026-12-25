-- FX:b19-screens -- the log of a document says what was done with a sheet (not only the two states), and the health card of
-- the consistency check says when it last ran.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'workflow.historyAction.Submit', N'en', N'Submitted', 1),
    (N'workflow.historyAction.Approve', N'en', N'Approved', 1),
    (N'workflow.historyAction.ApproveStep', N'en', N'Approval step signed', 1),
    (N'workflow.historyAction.Reject', N'en', N'Returned for edits', 1),
    (N'workflow.historyAction.Reopen', N'en', N'Sheet returned for edits', 1),
    (N'workflow.historyAction.Recall', N'en', N'Submission recalled', 1),
    (N'workflow.historyAction.SourceRefreshed', N'en', N'Source values came in', 1),
    (N'workflow.historyAction.WaitingValuesDecided', N'en', N'Waiting values decided', 1),
    (N'health.consistency.last', N'en', N'The data consistency check runs on schedule. The last finished check started {at} ({atLocal} server time).', 1),
    (N'health.consistency.none', N'en', N'No check has finished yet. The data consistency check starts by itself at night.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'workflow.historyAction.Submit', N'ru', N'Подано'),
    (N'workflow.historyAction.Submit', N'kz', N'Тапсырылды'),
    (N'workflow.historyAction.Approve', N'ru', N'Утверждено'),
    (N'workflow.historyAction.Approve', N'kz', N'Бекітілді'),
    (N'workflow.historyAction.ApproveStep', N'ru', N'Подписан шаг согласования'),
    (N'workflow.historyAction.ApproveStep', N'kz', N'Келісу қадамы қойылды'),
    (N'workflow.historyAction.Reject', N'ru', N'Возвращено на доработку'),
    (N'workflow.historyAction.Reject', N'kz', N'Пысықтауға қайтарылды'),
    (N'workflow.historyAction.Reopen', N'ru', N'Лист возвращён на редактирование'),
    (N'workflow.historyAction.Reopen', N'kz', N'Парақ өңдеуге қайтарылды'),
    (N'workflow.historyAction.Recall', N'ru', N'Подача отозвана'),
    (N'workflow.historyAction.Recall', N'kz', N'Тапсыру кері алынды'),
    (N'workflow.historyAction.SourceRefreshed', N'ru', N'Пришли значения из источника'),
    (N'workflow.historyAction.SourceRefreshed', N'kz', N'Дереккөзден мәндер келді'),
    (N'workflow.historyAction.WaitingValuesDecided', N'ru', N'Принято решение по ожидающим значениям'),
    (N'workflow.historyAction.WaitingValuesDecided', N'kz', N'Күтіп тұрған мәндер бойынша шешім қабылданды'),
    (N'health.consistency.last', N'ru', N'Проверка согласованности данных выполняется по расписанию. Последняя завершённая проверка началась {at} ({atLocal} по времени сервера).'),
    (N'health.consistency.last', N'kz', N'Деректердің келісімділігін тексеру кесте бойынша орындалады. Соңғы аяқталған тексеру {at} басталды (сервер уақыты бойынша {atLocal}).'),
    (N'health.consistency.none', N'ru', N'Ни одна проверка ещё не завершилась. Проверка согласованности данных запускается сама ночью.'),
    (N'health.consistency.none', N'kz', N'Әзірге бірде-бір тексеру аяқталған жоқ. Деректердің келісімділігін тексеру түнде өздігінен іске қосылады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
