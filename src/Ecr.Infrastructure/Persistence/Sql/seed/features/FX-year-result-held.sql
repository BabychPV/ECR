-- FX-year-result-held ── ru/kz: a methodology result of the whole year stays as it was approved while a month that shows it is approved ──
-- ⚠ kz: working translation, to be checked by the terminologist.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'inspector.issues.calc.yearHeld.problem', N'ru', N'Не пересчитано: {columns}'),
    (N'inspector.issues.calc.yearHeld.problem', N'kz', N'Қайта есептелмеді: {columns}'),
    (N'inspector.issues.calc.yearHeld.why', N'ru', N'Это число утверждено, поэтому оно остаётся: это одно значение на весь год. Утверждено: {months}. При расчёте сегодня число было бы другим. Новое число появится только после возврата листа в черновик во всех утверждённых месяцах и пересчёта; для этого нужно право возвращать документы (одного права утверждать недостаточно), а закрытый период сначала нужно открыть.'),
    (N'inspector.issues.calc.yearHeld.why', N'kz', N'Бұл сан бекітілген, сондықтан ол сақталады: бұл бүкіл жылға бір мән. Бекітілген: {months}. Бүгін есептелсе, сан басқа болар еді. Жаңа сан парақ барлық бекітілген айларда нобайға қайтарылып, қайта есептелгеннен кейін ғана шығады; ол үшін құжаттарды қайтару құқығы керек (бекіту құқығы ғана жеткіліксіз), ал жабық кезеңді алдымен ашу керек.'),
    (N'inspector.issues.calc.yearHeld.whyReleased', N'ru', N'Это число было утверждено в месяце, который уже возвращён в черновик. Новое число появится при следующем расчёте первого месяца года; если этот месяц закрыт, его сначала нужно открыть.'),
    (N'inspector.issues.calc.yearHeld.whyReleased', N'kz', N'Бұл сан қазір нобайға қайтарылған айда бекітілген болатын. Жаңа сан жылдың бірінші айы келесі рет есептелгенде шығады; егер ол ай жабық болса, оны алдымен ашу керек.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- FX-year-result-held ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'inspector.issues.calc.yearHeld.problem', N'en', N'Not recalculated: {columns}', 1),
    (N'inspector.issues.calc.yearHeld.why', N'en', N'This number was approved, so it stays: it is one value for the whole year. Approved: {months}. Calculated today, it would be different. A new number comes only after the sheet is returned to draft in every approved month and recalculated; that needs the right to return documents (approving alone is not enough), and a closed period has to be opened first.', 1),
    (N'inspector.issues.calc.yearHeld.whyReleased', N'en', N'This number was approved in a month that is back in draft now. A new number comes with the next calculation of the first month of the year; if that month is closed, it has to be opened first.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- FX-year-result-held ── end of section ──
