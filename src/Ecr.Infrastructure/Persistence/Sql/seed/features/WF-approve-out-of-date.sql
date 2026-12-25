-- WF:approve-out-of-date ── fx-approve-outdated: a submitted sheet whose numbers are out of date is approved only by a person who was told
-- what changed after the calculation and confirms it; the history keeps what they knew. ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'workflow.outOfDate.title', N'en', N'The numbers of this sheet are out of date', 1),
    (N'workflow.outOfDate.changed', N'en', N'Calculated on {date}. What the calculation uses has changed since then. If you approve now, the old numbers stay.', 1),
    (N'workflow.outOfDate.sourcesOnly', N'en', N'The calculation uses sheets that were not calculated again after their own data had changed. If you approve now, the old numbers stay.', 1),
    (N'workflow.outOfDate.neverCalculated', N'en', N'This month has not been calculated. If you approve now, it is approved without calculated numbers.', 1),
    (N'workflow.outOfDate.whatToDo', N'en', N'To approve new numbers instead, close this window and press “Return for edits”: the sheet is calculated and submitted again.', 1),
    (N'workflow.outOfDate.list', N'en', N'What changed after the calculation', 1),
    (N'workflow.outOfDate.sheet', N'en', N'{sheet} ({month})', 1),
    (N'workflow.outOfDate.sheetOtherMonth', N'en', N'{sheet} (another month)', 1),
    (N'workflow.outOfDate.cause.source', N'en', N'Source data', 1),
    (N'workflow.outOfDate.cause.permit', N'en', N'Data of the permit', 1),
    (N'workflow.outOfDate.cause.registry', N'en', N'Reference data', 1),
    (N'workflow.outOfDate.cause.other', N'en', N'Data changed', 1),
    (N'workflow.outOfDate.cause.notCalculatedAgain', N'en', N'Changed and not calculated again', 1),
    (N'workflow.outOfDate.cause.neverCalculated', N'en', N'Never calculated in this month', 1),
    (N'workflow.outOfDate.more', N'en', N'And {count} more', 1),
    (N'workflow.outOfDate.hidden', N'en', N'Sheets you may not see that also changed: {count}', 1),
    (N'workflow.outOfDate.approve', N'en', N'Approve the old numbers', 1),
    (N'workflow.outOfDate.readAgain', N'en', N'Not approved: it is not the same any more. The list is up to date now. Read it again and decide.', 1),
    (N'workflow.outOfDate.history', N'en', N'Approved with out-of-date numbers, calculated on {date}. Changed since then:', 1),
    (N'workflow.outOfDate.historySources', N'en', N'Approved with out-of-date numbers. The calculation used sheets not calculated again:', 1),
    (N'workflow.outOfDate.historyNeverCalculated', N'en', N'Approved although the month had not been calculated.', 1),
    (N'err.ECR-DOC-0409.approvalOutOfDate', N'en', N'The numbers of this sheet are out of date: changes after the calculation: {count}. The approval was not recorded. Open the sheet, press Approve, read what changed and confirm, or press “Return for edits” to have the sheet calculated again.', 1),
    (N'err.ECR-DOC-0409.approvalOutOfDateChanged', N'en', N'What you confirmed is not the same any more: changes after the calculation: {count}. The approval was not recorded. Read the list again and repeat the decision.', 1),
    (N'err.ECR-DOC-0409.approvalMonthMoved', N'en', N'Something was calculated or written in this month while your approval was waiting, so the approval was not recorded. Look at the numbers and what changed, and press Approve again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- ⚠ kz: a working translation, to be checked by a terminologist.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'workflow.outOfDate.title', N'ru', N'Числа на этом листе устарели'),
    (N'workflow.outOfDate.title', N'kz', N'Бұл парақтағы сандар ескірген'),
    (N'workflow.outOfDate.changed', N'ru', N'Рассчитано {date}. С тех пор изменилось то, что использует расчёт. Если утвердить сейчас, останутся старые числа.'),
    (N'workflow.outOfDate.changed', N'kz', N'{date} есептелген. Содан бері есептеу қолданатын деректер өзгерді. Қазір бекітсеңіз, ескі сандар қалады.'),
    (N'workflow.outOfDate.sourcesOnly', N'ru', N'Расчёт использует листы, которые не пересчитали после изменения их данных. Если утвердить сейчас, останутся старые числа.'),
    (N'workflow.outOfDate.sourcesOnly', N'kz', N'Есептеу деректері өзгергеннен кейін қайта есептелмеген парақтарды қолданады. Қазір бекітсеңіз, ескі сандар қалады.'),
    (N'workflow.outOfDate.neverCalculated', N'ru', N'Этот месяц не рассчитан. Если утвердить сейчас, он будет утверждён без рассчитанных чисел.'),
    (N'workflow.outOfDate.neverCalculated', N'kz', N'Бұл ай есептелмеген. Қазір бекітсеңіз, ол есептелген сандарсыз бекітіледі.'),
    (N'workflow.outOfDate.whatToDo', N'ru', N'Чтобы утвердить новые числа, закройте это окно и нажмите «Вернуть в работу»: лист пересчитают и подадут снова.'),
    (N'workflow.outOfDate.whatToDo', N'kz', N'Жаңа сандарды бекіту үшін бұл терезені жауып, «Жұмысқа қайтару» түймесін басыңыз: парақты қайта есептеп, қайта жібереді.'),
    (N'workflow.outOfDate.list', N'ru', N'Что изменилось после расчёта'),
    (N'workflow.outOfDate.list', N'kz', N'Есептеуден кейін не өзгерді'),
    (N'workflow.outOfDate.sheet', N'ru', N'{sheet} ({month})'),
    (N'workflow.outOfDate.sheet', N'kz', N'{sheet} ({month})'),
    (N'workflow.outOfDate.sheetOtherMonth', N'ru', N'{sheet} (другой месяц)'),
    (N'workflow.outOfDate.sheetOtherMonth', N'kz', N'{sheet} (басқа ай)'),
    (N'workflow.outOfDate.cause.source', N'ru', N'Данные источника'),
    (N'workflow.outOfDate.cause.source', N'kz', N'Дереккөз деректері'),
    (N'workflow.outOfDate.cause.permit', N'ru', N'Данные разрешения'),
    (N'workflow.outOfDate.cause.permit', N'kz', N'Рұқсат деректері'),
    (N'workflow.outOfDate.cause.registry', N'ru', N'Справочные данные'),
    (N'workflow.outOfDate.cause.registry', N'kz', N'Анықтамалық деректер'),
    (N'workflow.outOfDate.cause.other', N'ru', N'Данные изменены'),
    (N'workflow.outOfDate.cause.other', N'kz', N'Деректер өзгерді'),
    (N'workflow.outOfDate.cause.notCalculatedAgain', N'ru', N'Изменён и не пересчитан'),
    (N'workflow.outOfDate.cause.notCalculatedAgain', N'kz', N'Өзгерген, қайта есептелмеген'),
    (N'workflow.outOfDate.cause.neverCalculated', N'ru', N'В этом месяце не рассчитан'),
    (N'workflow.outOfDate.cause.neverCalculated', N'kz', N'Бұл айда есептелмеген'),
    (N'workflow.outOfDate.more', N'ru', N'И ещё {count}'),
    (N'workflow.outOfDate.more', N'kz', N'Тағы {count}'),
    (N'workflow.outOfDate.hidden', N'ru', N'Изменились и листы, которые вам не видны: {count}'),
    (N'workflow.outOfDate.hidden', N'kz', N'Сізге көрінбейтін парақтар да өзгерді: {count}'),
    (N'workflow.outOfDate.approve', N'ru', N'Утвердить старые числа'),
    (N'workflow.outOfDate.approve', N'kz', N'Ескі сандарды бекіту'),
    (N'workflow.outOfDate.readAgain', N'ru', N'Не утверждено: данные уже другие. Список обновлён. Прочитайте его ещё раз и решите.'),
    (N'workflow.outOfDate.readAgain', N'kz', N'Бекітілмеді: деректер енді басқа. Тізім жаңартылды. Оны қайта оқып, шешіңіз.'),
    (N'workflow.outOfDate.history', N'ru', N'Утверждено с устаревшими числами, рассчитанными {date}. С тех пор изменилось:'),
    (N'workflow.outOfDate.history', N'kz', N'{date} есептелген ескірген сандармен бекітілді. Содан бері өзгерген:'),
    (N'workflow.outOfDate.historySources', N'ru', N'Утверждено с устаревшими числами. Расчёт использовал непересчитанные листы:'),
    (N'workflow.outOfDate.historySources', N'kz', N'Ескірген сандармен бекітілді. Есептеу қайта есептелмеген парақтарды қолданды:'),
    (N'workflow.outOfDate.historyNeverCalculated', N'ru', N'Утверждено, хотя месяц не был рассчитан.'),
    (N'workflow.outOfDate.historyNeverCalculated', N'kz', N'Ай есептелмегенімен, бекітілді.'),
    (N'err.ECR-DOC-0409.approvalOutOfDate', N'ru', N'Числа на этом листе устарели: изменений после расчёта: {count}. Утверждение не записано. Откройте лист, нажмите «Утвердить», прочитайте, что изменилось, и подтвердите либо нажмите «Вернуть в работу», чтобы лист пересчитали.'),
    (N'err.ECR-DOC-0409.approvalOutOfDate', N'kz', N'Бұл парақтағы сандар ескірген: есептеуден кейінгі өзгерістер: {count}. Бекіту жазылмады. Парақты ашып, «Бекіту» түймесін басыңыз, не өзгергенін оқып, растаңыз немесе парақты қайта есептеу үшін «Жұмысқа қайтару» түймесін басыңыз.'),
    (N'err.ECR-DOC-0409.approvalOutOfDateChanged', N'ru', N'То, что вы подтвердили, уже изменилось: изменений после расчёта: {count}. Утверждение не записано. Прочитайте список ещё раз и повторите решение.'),
    (N'err.ECR-DOC-0409.approvalOutOfDateChanged', N'kz', N'Сіз растаған деректер енді басқа: есептеуден кейінгі өзгерістер: {count}. Бекіту жазылмады. Тізімді қайта оқып, шешімді қайталаңыз.'),
    (N'err.ECR-DOC-0409.approvalMonthMoved', N'ru', N'Пока утверждение ждало, в этом месяце что-то рассчитали или записали, поэтому оно не записано. Посмотрите на числа и на то, что изменилось, и нажмите «Утвердить» ещё раз.'),
    (N'err.ECR-DOC-0409.approvalMonthMoved', N'kz', N'Бекіту күтіп тұрғанда осы айда бірдеңе есептелді немесе жазылды, сондықтан бекіту жазылмады. Сандарды және не өзгергенін қарап, «Бекіту» түймесін қайта басыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
