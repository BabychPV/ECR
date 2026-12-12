-- CALCSUBJ:pi-streams ── ru/kz: потоки розрахунку з PI (integ-calc-pi-1, DESIGN calc-universal-pi §2–3): відмови API, адаптера і назва задачі синку ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-CALC-0404.calcSubjectStream', N'ru', N'Поток расчёта {calcSubjectId} не найден.'),
    (N'err.ECR-CALC-0404.calcSubjectStream', N'kz', N'{calcSubjectId} есеп ағыны табылмады.'),
    (N'err.ECR-CALC-0422.calcSubjectSyncTruncated', N'ru', N'Поток {code}: больше {max} строк за интервал — синхронизация неполная, отметка изменений не сдвинута.'),
    (N'err.ECR-CALC-0422.calcSubjectSyncTruncated', N'kz', N'{code} ағыны: аралыққа {max} жолдан көп — синхрондау толық емес, өзгеріс белгісі жылжымады.'),
    (N'err.ECR-CALC-0422.calcSubjectSyncColumn', N'ru', N'Поток {code}: в результате запроса нет колонки {column}.'),
    (N'err.ECR-CALC-0422.calcSubjectSyncColumn', N'kz', N'{code} ағыны: сұрау нәтижесінде {column} бағаны жоқ.'),
    (N'err.ECR-CALC-0422.calcSubjectStreamInvalid', N'ru', N'Настройка потока неверна: поле {field}.'),
    (N'err.ECR-CALC-0422.calcSubjectStreamInvalid', N'kz', N'Ағын баптауы қате: {field} өрісі.'),
    (N'err.ECR-CALC-0409.calcSubjectCodeTaken', N'ru', N'Код {code} уже занят.'),
    (N'err.ECR-CALC-0409.calcSubjectCodeTaken', N'kz', N'{code} коды бос емес.'),
    (N'err.ECR-INT-0422.querySelectOnly', N'ru', N'Запрос таблицы должен быть одним SELECT: другие операторы не выполняются.'),
    (N'err.ECR-INT-0422.querySelectOnly', N'kz', N'Кесте сұрауы бір SELECT болуы керек: басқа операторлар орындалмайды.'),
    (N'err.ECR-INT-0422.queryParameterMissing', N'ru', N'В запросе есть параметр @{parameter}, который не передан.'),
    (N'err.ECR-INT-0422.queryParameterMissing', N'kz', N'Сұрауда берілмеген @{parameter} параметрі бар.'),
    (N'jobs.kind.calcSubjectSync', N'ru', N'Синхронизация потока расчёта'),
    (N'jobs.kind.calcSubjectSync', N'kz', N'Есеп ағынын синхрондау')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:pi-streams ── кінець секції ──

-- CALCSUBJ:pi-streams ── en: потоки розрахунку з PI; ru/kz — порцією CALCSUBJ:pi-streams вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-CALC-0404.calcSubjectStream', N'en', N'Calculation stream {calcSubjectId} not found.', 1),
    (N'err.ECR-CALC-0422.calcSubjectSyncTruncated', N'en', N'Stream {code}: more than {max} rows in an interval — the sync is incomplete, the change watermark did not move.', 1),
    (N'err.ECR-CALC-0422.calcSubjectSyncColumn', N'en', N'Stream {code}: the query result has no column {column}.', 1),
    (N'err.ECR-CALC-0422.calcSubjectStreamInvalid', N'en', N'The stream configuration is invalid: field {field}.', 1),
    (N'err.ECR-CALC-0409.calcSubjectCodeTaken', N'en', N'Code {code} is already taken.', 1),
    (N'err.ECR-INT-0422.querySelectOnly', N'en', N'A table query must be a single SELECT: other statements are not run.', 1),
    (N'err.ECR-INT-0422.queryParameterMissing', N'en', N'The query has parameter @{parameter}, which was not passed.', 1),
    (N'jobs.kind.calcSubjectSync', N'en', N'Calculation stream sync', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:pi-streams ── кінець секції ──
