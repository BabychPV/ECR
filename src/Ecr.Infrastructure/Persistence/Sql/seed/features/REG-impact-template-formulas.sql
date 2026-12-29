-- REG:impact-template-formulas ── the impact list of template formulas is in REG-rt25-client.sql (integ-batch-2412d); here only the changed note ──
-- REG:impact-template-formulas ── changed texts (REG-rt25-client.sql): the note about a changed registry says what to do next ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'calculation.staleRegistry', N'ru', N'Справочник "{name}" изменён после расчёта',
     N'Справочник "{name}" изменён после расчёта. Чтобы учесть новые значения, пересчитайте период (закрытый период сначала откройте повторно)'),
    (N'calculation.staleRegistry', N'kz', N'"{name}" анықтамалығы есептеуден кейін өзгертілді',
     N'"{name}" анықтамалығы есептеуден кейін өзгертілді. Жаңа мәндерді ескеру үшін кезеңді қайта есептеңіз (жабық кезеңді алдымен қайта ашыңыз)'),
    (N'calculation.staleRegistry', N'en', N'Registry "{name}" was changed after the calculation',
     N'Registry "{name}" was changed after the calculation. To use the new values, recalculate the period (reopen a closed period first)')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- REG:impact-template-formulas ── кінець секції ──
