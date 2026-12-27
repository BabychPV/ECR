-- CALC:late-calculated-column -- a calculated column added after some months were approved: ru/kz --
-- kz: working translation, to be checked by the terminologist.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'calcResults.cell.addedLater', N'ru', N'Нет числа за {month}: период утверждён раньше, чем добавлена эта колонка. Чтобы число появилось, верните лист за этот период в черновик.'),
    (N'calcResults.cell.addedLater', N'kz', N'{month} үшін сан жоқ: кезең осы баған қосылғанға дейін бекітілген. Сан шығуы үшін парақты осы кезең бойынша нобайға қайтарыңыз.'),
    (N'calcResults.totalWithout', N'ru', N'без: {months}'),
    (N'calcResults.totalWithout', N'kz', N'мұнсыз: {months}'),
    (N'calcResults.totalWithoutHint', N'ru', N'Не вошли в сумму: {months}. Эти периоды утверждены раньше, чем добавлена эта колонка, поэтому числа в них нет; нулём они не считаются. После возврата такого периода в черновик он рассчитывается и входит в сумму.'),
    (N'calcResults.totalWithoutHint', N'kz', N'Қосындыға кірмеді: {months}. Бұл кезеңдер осы баған қосылғанға дейін бекітілген, сондықтан оларда сан жоқ; олар нөл деп саналмайды. Мұндай кезең нобайға қайтарылғаннан кейін есептеліп, қосындыға кіреді.'),
    (N'calcResults.legend.addedLater', N'ru', N'Утверждено до добавления колонки'),
    (N'calcResults.legend.addedLater', N'kz', N'Баған қосылғанға дейін бекітілген')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'calcResults.cell.addedLater', N'en', N'No number for {month}: the period was approved before this column was added. To get one, return the sheet to draft for that period.', 1),
    (N'calcResults.totalWithout', N'en', N'without {months}', 1),
    (N'calcResults.totalWithoutHint', N'en', N'Not in the total: {months}. These periods were approved before this column was added, so they have no number; they do not count as 0. After such a period is returned to draft, it is calculated and counted.', 1),
    (N'calcResults.legend.addedLater', N'en', N'Approved before the column was added', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- Texts that speak of columns now, not only of rows, and of the cases that are still refused.
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'inspector.issues.calc.yearMissing.problem', N'en',
     N'No result in new rows: {columns}',
     N'No result in new rows or a new column: {columns}'),
    (N'inspector.issues.calc.yearMissing.problem', N'ru',
     N'Нет результата в новых строках: {columns}',
     N'Нет результата в новых строках или в новой колонке: {columns}'),
    (N'inspector.issues.calc.yearMissing.problem', N'kz',
     N'Жаңа жолдарда нәтиже жоқ: {columns}',
     N'Жаңа жолдарда немесе жаңа бағанда нәтиже жоқ: {columns}'),
    (N'inspector.issues.calc.yearMissing.why', N'en',
     N'This is one value for the whole year, and it is calculated in the first month: {months}. That month was approved before the row was added, so the row was not calculated. To get the number, return the sheet to draft for that month: the calculation then starts by itself. That needs the right to return documents; if you do not have it, ask somebody who has. A closed period has to be opened first.',
     N'This is one value for the whole year, and it is calculated in the first month: {months}. That month was approved before the row or the column was added, so there was no calculation for it. To get the number, return the sheet to draft for that month: the calculation then starts by itself. That needs the right to return documents; if you do not have it, ask somebody who has. A closed period has to be opened first.'),
    (N'inspector.issues.calc.yearMissing.why', N'ru',
     N'Это одно значение на весь год, и рассчитывается оно в первом месяце: {months}. Этот месяц утвердили раньше, чем добавили строку, поэтому для неё расчёта не было. Чтобы число появилось, верните лист в черновик за этот месяц: пересчёт начнётся сам. Для этого нужно право возвращать документы; если у вас его нет, попросите того, у кого оно есть. Закрытый период сначала нужно открыть.',
     N'Это одно значение на весь год, и рассчитывается оно в первом месяце: {months}. Этот месяц утвердили раньше, чем добавили строку или колонку, поэтому для неё расчёта не было. Чтобы число появилось, верните лист в черновик за этот месяц: пересчёт начнётся сам. Для этого нужно право возвращать документы; если у вас его нет, попросите того, у кого оно есть. Закрытый период сначала нужно открыть.'),
    (N'inspector.issues.calc.yearMissing.why', N'kz',
     N'Бұл бүкіл жылға бір мән, ол бірінші айда есептеледі: {months}. Бұл ай жол қосылғанға дейін бекітілген, сондықтан ол жол үшін есептеу болған жоқ. Сан шығуы үшін парақты осы ай бойынша нобайға қайтарыңыз: қайта есептеу өзі басталады. Ол үшін құжаттарды қайтару құқығы керек; ол сізде болмаса, құқығы бар адамнан сұраңыз. Жабық кезеңді алдымен ашу керек.',
     N'Бұл бүкіл жылға бір мән, ол бірінші айда есептеледі: {months}. Бұл ай жол немесе баған қосылғанға дейін бекітілген, сондықтан ол үшін есептеу болған жоқ. Сан шығуы үшін парақты осы ай бойынша нобайға қайтарыңыз: қайта есептеу өзі басталады. Ол үшін құжаттарды қайтару құқығы керек; ол сізде болмаса, құқығы бар адамнан сұраңыз. Жабық кезеңді алдымен ашу керек.'),
    (N'err.ECR-DOC-0409.migrateLockedNewCalculated', N'en',
     N'The new version adds calculated columns: {columns}. Approved months would show a number nobody approved: {months}. Add the columns as ones that people fill in, or add them in the template of the next year. Or return these months to work, move the documents, then approve the months again.',
     N'In the new version approved periods would show a number nobody approved in these new columns: {columns}. Periods: {months}. Return these periods to work, move the documents, then approve the periods again. Or add the results to these columns in the template of the next year.'),
    (N'err.ECR-DOC-0409.migrateLockedNewCalculated', N'ru',
     N'Новая версия добавляет вычисляемые колонки: {columns}. Утверждённые месяцы показали бы число, которое никто не утверждал: {months}. Добавьте эти колонки как заполняемые людьми или добавьте их в шаблоне следующего года. Либо верните эти месяцы в работу, перенесите документы и утвердите месяцы снова.',
     N'В новой версии утверждённые периоды показали бы в новых колонках число, которое никто не утверждал: {columns}. Периоды: {months}. Верните эти периоды в работу, перенесите документы и утвердите периоды снова. Либо добавьте результаты в эти колонки в шаблоне следующего года.'),
    (N'err.ECR-DOC-0409.migrateLockedNewCalculated', N'kz',
     N'Жаңа нұсқа есептелетін бағандар қосады: {columns}. Бекітілген айлар ешкім бекітпеген санды көрсетер еді: {months}. Бұл бағандарды адамдар толтыратын етіп қосыңыз немесе келесі жылдың үлгісінде қосыңыз. Немесе осы айларды жұмысқа қайтарып, құжаттарды көшіріңіз де, айларды қайта бекітіңіз.',
     N'Жаңа нұсқада бекітілген кезеңдер жаңа бағандарда ешкім бекітпеген санды көрсетер еді: {columns}. Кезеңдер: {months}. Осы кезеңдерді жұмысқа қайтарып, құжаттарды көшіріңіз де, кезеңдерді қайта бекітіңіз. Немесе бұл бағандарға нәтижелерді келесі жылдың үлгісінде қосыңыз.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- CALC:late-calculated-column -- end of section --
