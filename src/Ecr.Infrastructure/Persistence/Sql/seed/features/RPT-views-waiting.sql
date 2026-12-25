-- RPT:views-waiting -- the report views wait for another run that builds them (kz to be checked)
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'health.reportviews.waiting', N'ru', N'Представления отчётов ждут другой запуск, который строит их сейчас; задача сама повторится через {minutes} мин. Если они будут ждать дольше {limit} мин, проверка станет жёлтой.'),
    (N'health.reportviews.waiting', N'kz', N'Есеп көріністері оларды қазір құрып жатқан басқа іске қосуды күтуде; тапсырма {minutes} мин кейін өзі қайталанады. Күту {limit} минуттан асса, тексеру сары болады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'health.reportviews.waiting', N'en', N'Report views wait for another run that is building them now; the job repeats in {minutes} min by itself. If they still wait after {limit} min, this turns yellow.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- RPT:views-waiting -- end --
