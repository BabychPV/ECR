-- COLL:source-event-identifier ── two events with the same start on the same equipment; one event with two rows; an event no mapping takes (`CoverageDetails`) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'coverageEvents.eventNoTemplateTakes', N'ru', N'Событие {event} ({eventId}) теперь приходит из {templates}, и ни одно сопоставление не записывает его в таблицу {table} документа {document}: у этого шаблона нет сопоставления с таблицей или условие «Только события, где» не пропускает событие. Строка {rowKey} сохраняет последние значения и по-прежнему учитывается, но больше не обновляется. Если событие относится к этой таблице, измените условие или создайте сопоставление. Если нет, очистите значения строки. Если месяц подан или утверждён, сначала верните его в работу.'),
    (N'coverageEvents.eventNoTemplateTakes', N'kz', N'{event} ({eventId}) оқиғасы енді {templates} арқылы келеді, бірақ оны {document} құжатының {table} кестесіне ешбір салыстыру жазбайды: бұл үлгінің кестемен салыстыруы жоқ немесе «Тек мына оқиғалар» шарты оқиғаны өткізбейді. {rowKey} жолы соңғы мәндерін сақтайды және әлі де есептеледі, бірақ енді жаңартылмайды. Оқиға осы кестеге жататын болса, шартты өзгертіңіз немесе салыстыру жасаңыз. Жатпайтын болса, жолдың мәндерін тазалаңыз. Ай ұсынылған немесе бекітілген болса, алдымен оны жұмысқа қайтарыңыз.'),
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
    (N'coverageEvents.eventNoTemplateTakes', N'en', N'Event {event} ({eventId}) now comes from {templates}, and no mapping writes it into table {table} of document {document}: that template has no mapping to the table, or the condition "Only events where" does not let the event in. Row {rowKey} keeps its last values and still counts, but it is not updated any more. If the event belongs to this table, change the condition or create a mapping. If not, clear the values of the row. If the month is submitted or approved, return it to work first.', 1),
    (N'coverageEvents.eventsSameStart', N'en', N'Events {event} ({eventId}) and {other} ({otherId}) now start at the same time ({start}, UTC) on the same equipment ({element}). Both rows are kept and updated. They can be told apart by their identifiers only: if the source gives one of them a new identifier, an extra row may appear. Check both events in the source: delete the extra one or correct its start.', 1),
    (N'coverageEvents.eventTwoRows', N'en', N'Event {event} ({eventId}) has two rows, so it is counted twice: row {rowKey} is not updated any more, row {otherRowKey} is. Compare them. If it is one and the same event, clear the values of row {rowKey} and delete it. If the month is submitted or approved, return it to work first.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:source-event-identifier ── end of section ──
