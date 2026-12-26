-- COLL:an105-recalc-state ── ru/kz: AN-105 / D2-03: стан аркуша чи періоду змінився під час перерахунку; власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-CALC-0409.recalcStateChanged', N'ru', N'Пока документ {documentId} пересчитывался, лист был подан или период {periodKey} закрыт. Новые результаты не применены, актуальными остаются прежние; пересчёт повторится с новым состоянием.'),
    (N'err.ECR-CALC-0409.recalcStateChanged', N'kz', N'{documentId} құжаты қайта есептеліп жатқанда парақ тапсырылды немесе {periodKey} кезеңі жабылды. Жаңа нәтижелер қолданылмады, алдыңғылары өзекті болып қалады; қайта есептеу жаңа күймен қайталанады.'),
    -- F243: the same during a submission or an approval, which nobody repeats but the person. kz: working translation, to be checked by the terminologist.
    (N'err.ECR-CALC-0409.sheetsChangedMeanwhile', N'ru', N'Пока этот лист подавался или утверждался, другой лист или другой месяц документа подали, утвердили или вернули в работу. Ничего не сохранено. Повторите действие: числа рассчитаются с новым состоянием.'),
    (N'err.ECR-CALC-0409.sheetsChangedMeanwhile', N'kz', N'Осы парақ тапсырылып немесе бекітіліп жатқанда құжаттың басқа парағы немесе басқа айы тапсырылды, бекітілді не жұмысқа қайтарылды. Ештеңе сақталған жоқ. Әрекетті қайталаңыз: сандар жаңа күймен есептеледі.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- COLL:an105-recalc-state ── кінець секції ──

-- COLL:an105-recalc-state ── AN-105 / D2-03: стан аркуша чи періоду змінився під час перерахунку; ru/kz — порцією COLL:an105-recalc-state нижче ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-CALC-0409.recalcStateChanged', N'en', N'While document {documentId} was being recalculated, a sheet was submitted or period {periodKey} was closed. The new results were not applied and the previous ones stay current; the recalculation repeats with the new state.', 1),
    (N'err.ECR-CALC-0409.sheetsChangedMeanwhile', N'en', N'While this sheet was being submitted or approved, another sheet or another month of the document was submitted, approved or returned for edits. Nothing was saved. Repeat the action: the numbers are calculated with the new state.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:an105-recalc-state ── кінець секції ──
