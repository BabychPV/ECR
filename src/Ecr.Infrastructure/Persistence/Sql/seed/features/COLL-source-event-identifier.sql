-- COLL:source-event-identifier ── two events with the same start on the same equipment; one event with two rows (`CoverageDetails`) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'coverageEvents.eventsSameStart', N'ru', N'События {event} ({eventId}) и {other} ({otherId}) теперь начинаются в одно и то же время ({start}, UTC) на одном оборудовании ({element}). Обе строки сохранены и обновляются. Различить их можно только по идентификатору: если источник даст одному из них новый, может появиться лишняя строка. Проверьте оба события в источнике: удалите лишнее или исправьте его начало.'),
    (N'coverageEvents.eventsSameStart', N'kz', N'{event} ({eventId}) және {other} ({otherId}) оқиғалары енді бір жабдықта ({element}) бір уақытта ({start}, UTC) басталады. Екі жол да сақталды және жаңартылады. Оларды тек идентификаторы бойынша ажыратуға болады: дереккөз біреуіне жаңа идентификатор берсе, артық жол пайда болуы мүмкін. Екі оқиғаны да дереккөзде тексеріңіз: артығын жойыңыз немесе басталу уақытын түзетіңіз.'),
    (N'coverageEvents.eventTwoRows', N'ru', N'У события {event} ({eventId}) две строки, поэтому оно учтено дважды: строка {rowKey} больше не обновляется, обновляется строка {otherRowKey}. Сравните их. Если это одно и то же событие, очистите значения строки {rowKey} и удалите её. Если месяц подан или утверждён, сначала верните его в работу.'),
    (N'coverageEvents.eventTwoRows', N'kz', N'{event} ({eventId}) оқиғасының екі жолы бар, сондықтан ол екі рет есептелген: {rowKey} жолы енді жаңартылмайды, {otherRowKey} жолы жаңартылады. Оларды салыстырыңыз. Егер бұл бір оқиға болса, {rowKey} жолының мәндерін тазалап, жолды жойыңыз. Ай ұсынылған немесе бекітілген болса, алдымен оны жұмысқа қайтарыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'coverageEvents.eventsSameStart', N'en', N'Events {event} ({eventId}) and {other} ({otherId}) now start at the same time ({start}, UTC) on the same equipment ({element}). Both rows are kept and updated. They can be told apart by their identifiers only: if the source gives one of them a new identifier, an extra row may appear. Check both events in the source: delete the extra one or correct its start.', 1),
    (N'coverageEvents.eventTwoRows', N'en', N'Event {event} ({eventId}) has two rows, so it is counted twice: row {rowKey} is not updated any more, row {otherRowKey} is. Compare them. If it is one and the same event, clear the values of row {rowKey} and delete it. If the month is submitted or approved, return it to work first.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:source-event-identifier ── end of section ──
