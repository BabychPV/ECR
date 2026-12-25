-- HEALTH:report-datasets-busy -- F78: check `reportdatasets` on /health/ready (`ReportDatasetsHealthCheck`) while the report views are being
-- rebuilt. kz: working translation, for the terminologist to verify.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'health.reportdatasets.busy', N'en', N'The state of report dataset views is not known at the moment: the database did not answer in time. This is usual while report views are being rebuilt; the next check asks again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'health.reportdatasets.busy', N'ru', N'Состояние представлений отчётных наборов сейчас неизвестно: база данных не ответила вовремя. Так бывает, пока представления отчётов перестраиваются; следующая проверка спросит снова.'),
    (N'health.reportdatasets.busy', N'kz', N'Есептік жиынтық көріністерінің күйі қазір белгісіз: дерекқор уақытында жауап бермеді. Есеп көріністері қайта құрылып жатқанда бұл қалыпты; келесі тексеру қайтадан сұрайды.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
