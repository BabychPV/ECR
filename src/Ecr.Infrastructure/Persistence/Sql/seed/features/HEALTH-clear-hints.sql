-- HEALTH:clear-hints -- ru/kz: F30 -- a hint names what is wrong, why, and what to do next --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'health.banner.titleMany', N'ru', N'Частей, требующих внимания: {count}'),
    (N'health.banner.titleMany', N'kz', N'Назар аударуды қажет ететін бөліктер: {count}'),
    (N'health.sources.reasonFailed', N'ru', N'последнее чтение не удалось'),
    (N'health.sources.reasonFailed', N'kz', N'соңғы оқу сәтсіз аяқталды'),
    (N'health.sources.reasonNever', N'ru', N'ещё не читалось'),
    (N'health.sources.reasonNever', N'kz', N'әлі оқылмаған'),
    (N'health.sources.reasonGap', N'ru', N'в собранных данных есть пробел'),
    (N'health.sources.reasonGap', N'kz', N'жиналған деректерде олқылық бар'),
    (N'health.sources.gapFrom', N'ru', N'начало самого старого пробела:'),
    (N'health.sources.gapFrom', N'kz', N'ең ескі олқылықтың басы:'),
    (N'health.sources.more', N'ru', N'и ещё {count}: полный список — в разделе «Источники данных»'),
    (N'health.sources.more', N'kz', N'тағы {count}: толық тізім «Деректер көздері» бөлімінде'),
    (N'health.sources.namesHidden', N'ru', N'Названия видят только те, у кого есть доступ к разделу «Источники данных». Попросите кого-то из них или администратора проверить эти сущности.'),
    (N'health.sources.namesHidden', N'kz', N'Атауларды тек «Деректер көздері» бөліміне рұқсаты барлар көреді. Осы нысандарды тексеруді солардың бірінен немесе әкімшіден сұраңыз.'),
    (N'documents.noCalculationResultsReasonsHint', N'ru', N'Расчёт выполнен, но ни одна методика не дала числа. Причина для каждой таблицы названа выше. Если число здесь нужно, устраните причину и нажмите F9 (Пересчитать).'),
    (N'documents.noCalculationResultsReasonsHint', N'kz', N'Есептеу орындалды, бірақ бірде-бір әдістеме сан бермеді. Әр кестенің себебі жоғарыда көрсетілген. Мұнда сан керек болса, себебін жойып, F9 (Қайта есептеу) басыңыз.'),
    (N'documents.calculationReasonsMore', N'ru', N'Ещё причин, не показанных здесь: {count}. Все они в замечаниях.'),
    (N'documents.calculationReasonsMore', N'kz', N'Мұнда көрсетілмеген тағы себептер: {count}. Барлығы ескертулерде.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO

-- HEALTH:clear-hints -- en --
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'health.banner.titleMany', N'en', N'Parts that need attention: {count}', 1),
    (N'health.sources.reasonFailed', N'en', N'the last read failed', 1),
    (N'health.sources.reasonNever', N'en', N'never read yet', 1),
    (N'health.sources.reasonGap', N'en', N'the collected data has a gap', 1),
    (N'health.sources.gapFrom', N'en', N'the oldest gap starts:', 1),
    (N'health.sources.more', N'en', N'and {count} more: the full list is in Sources', 1),
    (N'health.sources.namesHidden', N'en', N'The names are shown only to people who may open Sources. Ask one of them, or the administrator, to check these entities.', 1),
    (N'documents.noCalculationResultsReasonsHint', N'en', N'The calculation ran, but no methodology gave a number. The reason for each table is named above. If a number is expected here, remove the reason and press F9 (Recalculate).', 1),
    (N'documents.calculationReasonsMore', N'en', N'More reasons not shown here, all of them are in Issues: {count}', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

-- HEALTH:clear-hints -- changed texts of the sources card and of the empty results panel --
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'health.sources.gapsCount', N'en',
     N'Collection entities with a coverage gap: {count}.',
     N'Collection entities never read or with a gap in the collected data: {count}. Documents and calculations may miss their values. Open the item in Sources: the Read history tab shows what was read, and the button “Read from …” closes the gap; check the schedule.'),
    (N'health.sources.gapsCount', N'ru',
     N'Сущности сбора с пробелом в покрытии: {count}.',
     N'Сущности сбора, которые ещё не читались или собраны с пробелом: {count}. В документах и расчётах может не хватать их значений. Откройте элемент в разделе «Источники данных»: на вкладке «История чтения» видно, что прочитано, а кнопка «Прочитать с …» закрывает пробел; проверьте расписание.'),
    (N'health.sources.gapsCount', N'kz',
     N'Қамтуында олқылығы бар жинау нысандары: {count}.',
     N'Әлі оқылмаған немесе деректері олқылықпен жиналған жинау нысандары: {count}. Құжаттар мен есептеулерде олардың мәндері жетіспеуі мүмкін. Элементті «Деректер көздері» бөлімінде ашыңыз: «Оқу тарихы» қойындысында не оқылғаны көрінеді, ал «… бастап оқу» түймесі олқылықты жабады; кестені тексеріңіз.'),
    (N'documents.noCalculationResultsHint', N'en',
     N'Either the document has not been recalculated yet, or no methodology is bound to its columns.',
     N'These are the numbers of methodologies. Either the document has not been recalculated for this period yet, or no methodology is bound to its columns. Press F9 (Recalculate). If it stays empty, ask the methodologist whether a methodology should be bound; the numbers of template formulas are in the tables themselves.'),
    (N'documents.noCalculationResultsHint', N'ru',
     N'Либо документ ещё не пересчитывался, либо к его столбцам не привязана ни одна методика.',
     N'Здесь показываются числа методик. Либо документ ещё не пересчитывался за этот период, либо к его столбцам не привязана ни одна методика. Нажмите F9 (Пересчитать). Если останется пусто, спросите методолога, нужна ли здесь методика; числа формул шаблона находятся в самих таблицах.'),
    (N'documents.noCalculationResultsHint', N'kz',
     N'Не құжат әлі қайта есептелмеген, не оның бағандарына ешбір әдістеме байланыстырылмаған.',
     N'Мұнда әдістемелердің сандары көрсетіледі. Не құжат осы кезең үшін әлі қайта есептелмеген, не оның бағандарына ешбір әдістеме байланыстырылмаған. F9 (Қайта есептеу) басыңыз. Бос қалса, мұнда әдістеме керек пе, әдіскерден сұраңыз; үлгі формулаларының сандары кестелердің өзінде.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
