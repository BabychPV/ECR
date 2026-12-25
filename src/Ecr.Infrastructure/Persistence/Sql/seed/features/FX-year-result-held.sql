-- FX-year-result-held ── ru/kz: a methodology result of the whole year stays as it was approved while a month that shows it is approved ──
-- ⚠ kz: working translation, to be checked by the terminologist.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'inspector.issues.calc.yearMissing.problem', N'ru', N'Нет результата в новых строках или в новой колонке: {columns}'),
    (N'inspector.issues.calc.yearMissing.problem', N'kz', N'Жаңа жолдарда немесе жаңа бағанда нәтиже жоқ: {columns}'),
    (N'inspector.issues.calc.yearMissing.why', N'ru', N'Это одно значение на весь год, и рассчитывается оно в первом месяце: {months}. Этот месяц утвердили раньше, чем добавили строку или колонку, поэтому для неё расчёта не было. Чтобы число появилось, верните лист в черновик за этот месяц: пересчёт начнётся сам. Для этого нужно право возвращать документы; если у вас его нет, попросите того, у кого оно есть. Закрытый период сначала нужно открыть.'),
    (N'inspector.issues.calc.yearMissing.why', N'kz', N'Бұл бүкіл жылға бір мән, ол бірінші айда есептеледі: {months}. Бұл ай жол немесе баған қосылғанға дейін бекітілген, сондықтан ол үшін есептеу болған жоқ. Сан шығуы үшін парақты осы ай бойынша нобайға қайтарыңыз: қайта есептеу өзі басталады. Ол үшін құжаттарды қайтару құқығы керек; ол сізде болмаса, құқығы бар адамнан сұраңыз. Жабық кезеңді алдымен ашу керек.'),
    (N'inspector.issues.calc.yearHeld.problem', N'ru', N'Не пересчитано: {columns}'),
    (N'inspector.issues.calc.yearHeld.problem', N'kz', N'Қайта есептелмеді: {columns}'),
    (N'inspector.issues.calc.yearHeld.why', N'ru', N'Это число утверждено, поэтому оно остаётся: это одно значение на весь год. Утверждено: {months}. При расчёте сегодня число было бы другим. Новое число появится только после возврата листа в черновик во всех утверждённых месяцах и пересчёта; для этого нужно право возвращать документы (одного права утверждать недостаточно), а закрытый период сначала нужно открыть.'),
    (N'inspector.issues.calc.yearHeld.why', N'kz', N'Бұл сан бекітілген, сондықтан ол сақталады: бұл бүкіл жылға бір мән. Бекітілген: {months}. Бүгін есептелсе, сан басқа болар еді. Жаңа сан парақ барлық бекітілген айларда нобайға қайтарылып, қайта есептелгеннен кейін ғана шығады; ол үшін құжаттарды қайтару құқығы керек (бекіту құқығы ғана жеткіліксіз), ал жабық кезеңді алдымен ашу керек.'),
    (N'inspector.issues.calc.yearHeld.whyMethodology', N'ru', N'Это число утверждено, поэтому оно остаётся: это одно значение на весь год. Утверждено: {months}. Его рассчитала методология, которая была у столбца при утверждении. Сейчас у столбца другая методология или её нет, и новый результат ждёт. Число в строках, добавленных после утверждения, если оно есть, тоже от прежней методологии и тогда будет заменено. Новый результат появится только после возврата листа в черновик во всех утверждённых месяцах и пересчёта; для этого нужно право возвращать документы (одного права утверждать недостаточно), а закрытый период сначала нужно открыть.'),
    (N'inspector.issues.calc.yearHeld.whyMethodology', N'kz', N'Бұл сан бекітілген, сондықтан ол сақталады: бұл бүкіл жылға бір мән. Бекітілген: {months}. Оны бекіту кезінде бағанда болған әдістеме есептеген. Қазір бағанда басқа әдістеме бар немесе әдістеме жоқ, ал жаңа нәтиже күтіп тұр. Бекітуден кейін қосылған жолдардағы сан, егер ол болса, бұрынғы әдістемеден алынған және сол кезде ауыстырылады. Жаңа нәтиже парақ барлық бекітілген айларда нобайға қайтарылып, қайта есептелгеннен кейін ғана шығады; ол үшін құжаттарды қайтару құқығы керек (бекіту құқығы ғана жеткіліксіз), ал жабық кезеңді алдымен ашу керек.'),
    (N'inspector.issues.calc.yearHeld.whyReleased', N'ru', N'Это число было утверждено в месяце, который уже возвращён в черновик. Новое число появится при следующем расчёте первого месяца года; если этот месяц закрыт, его сначала нужно открыть.'),
    (N'inspector.issues.calc.yearHeld.whyReleased', N'kz', N'Бұл сан қазір нобайға қайтарылған айда бекітілген болатын. Жаңа сан жылдың бірінші айы келесі рет есептелгенде шығады; егер ол ай жабық болса, оны алдымен ашу керек.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- FX-year-result-held ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'inspector.issues.calc.yearMissing.problem', N'en', N'No result in new rows or a new column: {columns}', 1),
    (N'inspector.issues.calc.yearMissing.why', N'en', N'This is one value for the whole year, and it is calculated in the first month: {months}. That month was approved before the row or the column was added, so there was no calculation for it. To get the number, return the sheet to draft for that month: the calculation then starts by itself. That needs the right to return documents; if you do not have it, ask somebody who has. A closed period has to be opened first.', 1),
    (N'inspector.issues.calc.yearHeld.problem', N'en', N'Not recalculated: {columns}', 1),
    (N'inspector.issues.calc.yearHeld.why', N'en', N'This number was approved, so it stays: it is one value for the whole year. Approved: {months}. Calculated today, it would be different. A new number comes only after the sheet is returned to draft in every approved month and recalculated; that needs the right to return documents (approving alone is not enough), and a closed period has to be opened first.', 1),
    (N'inspector.issues.calc.yearHeld.whyMethodology', N'en', N'This number was approved, so it stays: it is one value for the whole year. Approved: {months}. It comes from the methodology the column had when it was approved. The column has another methodology now, or none, and the new result waits. A number in rows added after the approval, if there is one, also comes from the earlier methodology and is replaced then. The new result comes only after the sheet is returned to draft in every approved month and recalculated; that needs the right to return documents (approving alone is not enough), and a closed period has to be opened first.', 1),
    (N'inspector.issues.calc.yearHeld.whyReleased', N'en', N'This number was approved in a month that is back in draft now. A new number comes with the next calculation of the first month of the year; if that month is closed, it has to be opened first.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- FX-year-result-held ── end of section ──
