-- DOC:move-waiting-values ── ru/kz: a document with values of a source that wait to be written is not moved to another project
-- (tools/document-move); which values, what holds them and what to do; en - below. kz: a working translation, to be checked by a terminologist ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'documentMove.waiting.refused', N'ru', N'Документ не перенесён: значения источника ждут записи ({count}). Этот перенос не может взять их с собой, а оставленные они были бы потеряны.'),
    (N'documentMove.waiting.refused', N'kz', N'Құжат көшірілмеді: дереккөз мәндері жазылуды күтіп тұр ({count}). Бұл көшіру оларды өзімен бірге ала алмайды, ал қалдырылса, олар жоғалар еді.'),
    (N'documentMove.waiting.relocated', N'ru', N'Целевой проект помесячный, поэтому эти столбцы переходят в период своего месяца, а для ждущего значения там ещё нет места.'),
    (N'documentMove.waiting.relocated', N'kz', N'Мақсатты жоба айлық, сондықтан бұл бағандар өз айының кезеңіне көшеді, ал күтіп тұрған мәнге онда әлі орын жоқ.'),
    (N'documentMove.waiting.reopen', N'ru', N'Утверждённый период сам не меняется. Переоткройте для правок: {months}. Закрытый период сначала нужно открыть. Когда значения запишутся, утвердите снова, затем ещё раз выполните PreImage и перенос.'),
    (N'documentMove.waiting.reopen', N'kz', N'Бекітілген кезең өздігінен өзгермейді. Өңдеуге қайта ашыңыз: {months}. Жабық кезеңді алдымен ашу керек. Мәндер жазылғаннан кейін қайта бекітіңіз, содан соң PreImage мен көшіруді қайта орындаңыз.'),
    (N'documentMove.waiting.collect', N'ru', N'Не удерживаются утверждённым периодом: {count}. Соберите источник ещё раз и посмотрите замечания документа, затем ещё раз выполните PreImage и перенос.'),
    (N'documentMove.waiting.collect', N'kz', N'Бекітілген кезең ұстап тұрмағандары: {count}. Дереккөзді қайта жинап, құжат ескертулерін қараңыз, содан соң PreImage мен көшіруді қайта орындаңыз.'),
    (N'documentMove.waiting.cells', N'ru', N'Где они ждут (все есть в замечаниях документа): {cells}'),
    (N'documentMove.waiting.cells', N'kz', N'Олар қайда күтіп тұр (бәрі құжат ескертулерінде бар): {cells}'),
    (N'documentMove.waiting.cell', N'ru', N'{sheet}, {table}, строка {row}, столбец {column}, {month}: {value}'),
    (N'documentMove.waiting.cell', N'kz', N'{sheet}, {table}, {row} жолы, {column} бағаны, {month}: {value}')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- DOC:move-waiting-values ── кінець секції ──
-- DOC:move-waiting-values ── en; ru/kz - above. Move-Document.sql has the same English texts for a database without the keys ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'documentMove.waiting.refused', N'en', N'The document was not moved: values of a source wait to be written ({count}). This move cannot take them along, and left behind they would be lost.', 1),
    (N'documentMove.waiting.relocated', N'en', N'The target project is monthly, so these columns move to the period of their own month, and a waiting value has no place there yet.', 1),
    (N'documentMove.waiting.reopen', N'en', N'An approved period never changes by itself. Reopen for edits: {months}. A closed period has to be opened first. When the values are written, approve again, then run PreImage and the move once more.', 1),
    (N'documentMove.waiting.collect', N'en', N'Not held back by an approved period: {count}. Collect the source again and look at Issues of the document, then run PreImage and the move once more.', 1),
    (N'documentMove.waiting.cells', N'en', N'Where they wait (all of them are in Issues of the document): {cells}', 1),
    (N'documentMove.waiting.cell', N'en', N'{sheet}, {table}, row {row}, column {column}, {month}: {value}', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- DOC:move-waiting-values ── кінець секції ──
