-- CALC:number-not-calculated -- fx-late-row-year-number-missing: a cell of an approved month that never had a number: empty, and the reason is said.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.calcError.notCalculated', N'en', N'Not calculated: the period was approved when this cell had no number yet · since {when}. The number comes only after the sheet is returned to draft and recalculated; that needs the right to return documents (approving alone is not enough), and a closed period has to be opened first.', 1),
    (N'document.formulaErrors.notCalculated', N'en', N'not calculated: the period was approved when the cell had no number yet', 1),
    (N'document.formulaErrors.notCalculatedTitle', N'en', N'Numbers not calculated because the period is approved', 1),
    (N'document.formulaErrors.notCalculatedSummary', N'en', N'Cells: {count} · empty until the sheet is returned to draft and recalculated', 1),
    (N'document.calcIssues.notCalculated.title', N'en', N'Numbers not calculated because the period is approved', 1),
    (N'inspector.issues.calc.notCalculated.problem', N'en', N'Numbers not calculated because the period is approved', 1),
    (N'inspector.issues.calc.notCalculated.why', N'en', N'The period was approved when these cells had no number yet; the row or a value was added later. The numbers come only after the sheet is returned to draft and recalculated; that needs the right to return documents (approving alone is not enough), and a closed period has to be opened first.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.calcError.notCalculated', N'ru', N'Не рассчитано: период утверждён, когда в этой ячейке ещё не было числа · с {when}. Число появится только после возврата листа в черновик и пересчёта; для этого нужно право возвращать документы (одного права утверждать недостаточно), а закрытый период сначала нужно открыть.'),
    (N'grid.calcError.notCalculated', N'kz', N'Есептелмеді: кезең бекітілгенде бұл ұяшықта әлі сан болған жоқ · {when} бастап. Сан парақ нобайға қайтарылып, қайта есептелгеннен кейін ғана шығады; ол үшін құжаттарды қайтару құқығы керек (бекіту құқығы ғана жеткіліксіз), ал жабық кезеңді алдымен ашу керек.'),
    (N'document.formulaErrors.notCalculated', N'ru', N'не рассчитано: период утверждён, когда в ячейке ещё не было числа'),
    (N'document.formulaErrors.notCalculated', N'kz', N'есептелмеді: кезең бекітілгенде ұяшықта әлі сан болған жоқ'),
    (N'document.formulaErrors.notCalculatedTitle', N'ru', N'Числа не рассчитаны, потому что период утверждён'),
    (N'document.formulaErrors.notCalculatedTitle', N'kz', N'Кезең бекітілгендіктен есептелмеген сандар'),
    (N'document.formulaErrors.notCalculatedSummary', N'ru', N'Ячеек: {count} · пусто до возврата листа в черновик и пересчёта'),
    (N'document.formulaErrors.notCalculatedSummary', N'kz', N'Ұяшықтар: {count} · парақ нобайға қайтарылып, қайта есептелгенше бос'),
    (N'document.calcIssues.notCalculated.title', N'ru', N'Числа не рассчитаны, потому что период утверждён'),
    (N'document.calcIssues.notCalculated.title', N'kz', N'Кезең бекітілгендіктен есептелмеген сандар'),
    (N'inspector.issues.calc.notCalculated.problem', N'ru', N'Числа не рассчитаны, потому что период утверждён'),
    (N'inspector.issues.calc.notCalculated.problem', N'kz', N'Кезең бекітілгендіктен есептелмеген сандар'),
    (N'inspector.issues.calc.notCalculated.why', N'ru', N'Период утверждён, когда в этих ячейках ещё не было чисел; строка или значение добавлены позже. Числа появятся только после возврата листа в черновик и пересчёта; для этого нужно право возвращать документы (одного права утверждать недостаточно), а закрытый период сначала нужно открыть.'),
    (N'inspector.issues.calc.notCalculated.why', N'kz', N'Кезең бекітілгенде бұл ұяшықтарда әлі сан болған жоқ; жол немесе мән кейін қосылды. Сандар парақ нобайға қайтарылып, қайта есептелгеннен кейін ғана шығады; ол үшін құжаттарды қайтару құқығы керек (бекіту құқығы ғана жеткіліксіз), ал жабық кезеңді алдымен ашу керек.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
