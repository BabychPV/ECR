-- METH:binding-change-marks ── ru/kz: names of the changes of a binding of a published methodology; en - below ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'audit.originLabel.CalculationSettings', N'ru', N'Настройки расчёта'),
    (N'audit.originLabel.CalculationSettings', N'kz', N'Есептеу баптаулары'),
    (N'inspector.resultsOutOfDateSettingsHint', N'ru', N'Изменилась привязка методологии или фильтр её строк, поэтому числа этого периода устарели. Открытый период система пересчитывает сама. Если отметка остаётся, пересчитайте период кнопкой «Пересчитать».'),
    (N'inspector.resultsOutOfDateSettingsHint', N'kz', N'Әдістеменің байланыстыруы немесе жолдар сүзгісі өзгерді, сондықтан осы кезеңнің сандары ескірген. Ашық кезеңді жүйе өзі қайта есептейді. Белгі қалып қойса, кезеңді «Қайта есептеу» батырмасымен қайта есептеңіз.'),
    (N'audit.entityLabel.calc.MethodologyRowFilter', N'ru', N'Фильтр строк методики'),
    (N'audit.entityLabel.calc.MethodologyRowFilter', N'kz', N'Әдістеме жолдарының сүзгісі'),
    (N'publish.warning.bindingAddedOff', N'ru', N'Выход «{output}» привязан к столбцу {table}.{column}, но привязка выключена: она изменила бы уже утверждённые числа. Утверждённых периодов: {count}. Например (документ, период): {examples}. Чтобы её включить, верните эти листы в работу, затем включите привязку в списке привязок методики. Если у методики нет другой включённой привязки, до этого её следующую версию опубликовать нельзя.'),
    (N'publish.warning.bindingAddedOff', N'kz', N'«{output}» шығысы {table}.{column} бағанына байланыстырылды, бірақ байланыстыру өшірулі: ол бекітілген сандарды өзгертер еді. Бекітілген кезеңдер: {count}. Мысалы (құжат, кезең): {examples}. Оны қосу үшін осы парақтарды жұмысқа қайтарып, содан кейін әдістеменің байланыстырулар тізімінде байланыстыруды қосыңыз. Әдістеменің басқа қосулы байланыстыруы болмаса, оған дейін келесі нұсқасын жариялау мүмкін емес.'),
    (N'methodologies.switchedOffApproved', N'ru', N'{output} → {column}: выключена из-за утверждённых периодов ({count})'),
    (N'methodologies.switchedOffApproved', N'kz', N'{output} → {column}: бекітілген кезеңдерге байланысты өшірулі ({count})'),
    (N'methodologies.switchedOffMonth', N'ru', N'Документ {document}, {period}'),
    (N'methodologies.switchedOffMonth', N'kz', N'{document}-құжат, {period}'),
    (N'methodologies.switchedOffMore', N'ru', N'и ещё {count}'),
    (N'methodologies.switchedOffMore', N'kz', N'және тағы {count}'),
    (N'methodologies.switchedOffOpenBindings', N'ru', N'Открыть привязки методики'),
    (N'methodologies.switchedOffOpenBindings', N'kz', N'Әдістеменің байланыстыруларын ашу'),
    (N'documents.migrateKindBindingsDiffer', N'ru', N'Другие привязки расчёта'),
    (N'documents.migrateKindBindingsDiffer', N'kz', N'Есептеу байланыстырулары басқа'),
    (N'documents.migrateBindingsDifferHint', N'ru', N'У расчётных столбцов на листах, утверждённых до обновления, в новой версии другие привязки, поэтому числа на этих листах изменились бы. Столбцы и привязки перечислены ниже. Верните эти листы в работу или сделайте привязки новой версии такими же, затем повторите проверку.'),
    (N'documents.migrateBindingsDifferHint', N'kz', N'Жаңартуға дейін бекітілген парақтардағы есептелетін бағандардың жаңа нұсқада байланыстырулары басқа, сондықтан бұл парақтардағы сандар өзгерер еді. Бағандар мен байланыстырулар төменде көрсетілген. Осы парақтарды жұмысқа қайтарыңыз немесе жаңа нұсқаның байланыстыруларын бірдей етіңіз, содан кейін тексеруді қайталаңыз.'),
    (N'err.ECR-DOC-0409.migrateBindingsChanged', N'ru', N'Перенос не завершён, и до его завершения никто не может вводить данные в этом проекте. Пока данные переносились, привязки расчёта изменились, и числа на листах, утверждённых до обновления, стали бы другими. Отличается столбцов: {count}. Например (старая версия → новая версия): {columns}. Сделайте привязки новой версии такими же, как в старой, и запустите тот же перенос снова: он продолжится с места остановки.'),
    (N'err.ECR-DOC-0409.migrateBindingsChanged', N'kz', N'Көшіру аяқталмады, және ол аяқталғанша бұл жобаға ешкім деректер енгізе алмайды. Деректер көшірілген кезде есептеу байланыстырулары өзгерді, сондықтан жаңартуға дейін бекітілген парақтардағы сандар басқаша болар еді. Айырмашылығы бар бағандар: {count}. Мысалы (ескі нұсқа → жаңа нұсқа): {columns}. Жаңа нұсқаның байланыстыруларын ескі нұсқадағыдай етіп, сол көшіруді қайта іске қосыңыз: ол тоқтаған жерінен жалғасады.'),
    (N'err.ECR-CALC-0422.bindingChangesApproved', N'ru', N'Привязка выхода «{outputCode}» к столбцу «{columnCode}» не сохранена: она изменила бы уже утверждённые числа. Утверждённых периодов: {count}. Например (лист, документ, период): {examples}. Знак (+) — копия листа. Верните эти листы в работу и сохраните привязку снова.'),
    (N'err.ECR-CALC-0422.bindingChangesApproved', N'kz', N'«{outputCode}» шығысын «{columnCode}» бағанына байланыстыру сақталмады: ол бекітілген сандарды өзгертер еді. Бекітілген кезеңдер: {count}. Мысалы (парақ, құжат, кезең): {examples}. (+) белгісі — парақтың көшірмесі. Осы парақтарды жұмысқа қайтарып, байланыстыруды қайта сақтаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- METH:binding-change-marks ── кінець секції ──
-- METH:binding-change-marks ── en; ru/kz - above ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'audit.originLabel.CalculationSettings', N'en', N'Calculation settings', 1),
    (N'inspector.resultsOutOfDateSettingsHint', N'en', N'A binding of a methodology or its row filter changed, so the numbers of this period are out of date. The system recalculates an open period by itself. If the mark stays, recalculate the period with the Recalculate button.', 1),
    (N'audit.entityLabel.calc.MethodologyRowFilter', N'en', N'Methodology row filter', 1),
    (N'publish.warning.bindingAddedOff', N'en', N'Output {output} is bound to column {table}.{column}, but the binding is switched off: it would change numbers that are already approved. Approved periods: {count}. For example (document, period): {examples}. To switch it on, return these sheets to work, then switch the binding on in the list of bindings of the methodology. If the methodology has no other binding that is switched on, its next version cannot be published until then.', 1),
    (N'methodologies.switchedOffApproved', N'en', N'{output} → {column}: switched off because of approved periods ({count})', 1),
    (N'methodologies.switchedOffMonth', N'en', N'Document {document}, {period}', 1),
    (N'methodologies.switchedOffMore', N'en', N'and {count} more', 1),
    (N'methodologies.switchedOffOpenBindings', N'en', N'Open the bindings of the methodology', 1),
    (N'documents.migrateKindBindingsDiffer', N'en', N'Other calculation bindings', 1),
    (N'documents.migrateBindingsDifferHint', N'en', N'Calculated columns on sheets approved before the update have other bindings in the new version, so the numbers on these sheets would change. The columns and the bindings are listed below. Return these sheets to work or make the bindings of the new version the same, then repeat the check.', 1),
    (N'err.ECR-DOC-0409.migrateBindingsChanged', N'en', N'The move is not finished, and until it is finished nobody can enter data in this project. The calculation bindings were changed while the data was being moved, and numbers on sheets approved before the update would change. Columns that differ: {count}. For example (old version → new version): {columns}. Make the bindings of the new version the same as those of the old one, then start the same move again: it will continue from where it stopped.', 1),
    (N'err.ECR-CALC-0422.bindingChangesApproved', N'en', N'The binding of output "{outputCode}" to column "{columnCode}" was not saved: it would change numbers that are already approved. Approved periods: {count}. For example (sheet, document, period): {examples}. The sign (+) marks a copy of a sheet. Return these sheets to work, then save the binding again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- METH:binding-change-marks ── кінець секції ──
-- METH:binding-change-marks ── changed texts: a month is out of date also after a change of the calculation settings ──
-- The two hints were changed before by MIGR:row-journal (template version); its rows bring an older base straight to this text.
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'documents.calculationResultsStaleHint', N'en',
     N'The inputs changed after the last recalculation, so these numbers no longer match the data. Recalculate the sheet before submitting it.',
     N'The input data or the calculation settings changed after the last recalculation, so these numbers are out of date. Recalculate the sheet before submitting it.'),
    (N'documents.calculationResultsStaleHint', N'ru',
     N'Входные значения изменились после последнего пересчёта, поэтому эти числа больше не соответствуют данным. Пересчитайте лист перед подачей.',
     N'Входные данные или настройки расчёта изменились после последнего пересчёта, поэтому эти числа устарели. Пересчитайте лист перед подачей.'),
    (N'documents.calculationResultsStaleHint', N'kz',
     N'Соңғы қайта есептеуден кейін кіріс мәндері өзгерді, сондықтан бұл сандар енді деректерге сәйкес келмейді. Тапсыру алдында парақты қайта есептеңіз.',
     N'Соңғы қайта есептеуден кейін кіріс деректері немесе есептеу баптаулары өзгерді, сондықтан бұл сандар ескірген. Тапсыру алдында парақты қайта есептеңіз.'),
    (N'document.staleResults.hint', N'en',
     N'Input data or the template version was changed after the last calculation. Recalculate to refresh the results.',
     N'Input data, calculation settings or the template version were changed after the last calculation. Recalculate to refresh the results.'),
    (N'document.staleResults.hint', N'ru',
     N'Входные данные или версия шаблона изменены после последнего расчёта. Пересчитайте, чтобы обновить результаты.',
     N'Входные данные, настройки расчёта или версия шаблона изменены после последнего расчёта. Пересчитайте, чтобы обновить результаты.'),
    (N'document.staleResults.hint', N'kz',
     N'Кіріс деректер немесе үлгі нұсқасы соңғы есептеуден кейін өзгерген. Нәтижелерді жаңарту үшін қайта есептеңіз.',
     N'Кіріс деректер, есептеу баптаулары немесе үлгі нұсқасы соңғы есептеуден кейін өзгерген. Нәтижелерді жаңарту үшін қайта есептеңіз.'),
    (N'document.staleResults.hintSince', N'en',
     N'Input data or the template version was changed on {date}, after the last calculation. Recalculate to refresh the results.',
     N'Input data, calculation settings or the template version were changed on {date}, after the last calculation. Recalculate to refresh the results.'),
    (N'document.staleResults.hintSince', N'ru',
     N'Входные данные или версия шаблона изменены {date}, после последнего расчёта. Пересчитайте, чтобы обновить результаты.',
     N'Входные данные, настройки расчёта или версия шаблона изменены {date}, после последнего расчёта. Пересчитайте, чтобы обновить результаты.'),
    (N'document.staleResults.hintSince', N'kz',
     N'Кіріс деректер немесе үлгі нұсқасы {date} күні, соңғы есептеуден кейін өзгерген. Нәтижелерді жаңарту үшін қайта есептеңіз.',
     N'Кіріс деректер, есептеу баптаулары немесе үлгі нұсқасы {date} күні, соңғы есептеуден кейін өзгерген. Нәтижелерді жаңарту үшін қайта есептеңіз.')
       ) AS v ([Key], Lang, OldVal, NewVal);
GO
-- METH:binding-change-marks ── кінець секції ──
