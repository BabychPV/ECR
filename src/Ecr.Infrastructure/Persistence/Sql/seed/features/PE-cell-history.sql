-- PE:cell-history ── ru/kz: History комірки Q-17 — зміни з періоду-власника (не-місячна колонка — якір року); власна порція; en — порція #UiEn нижче ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'inspector.history.ownerPeriodNote', N'ru', N'Изменено в периоде {period} — значение общее для всех месяцев года.'),
    (N'inspector.history.ownerPeriodNote', N'kz', N'{period} кезеңінде өзгертілген — мән жылдың барлық айларына ортақ.'),
    (N'inspector.history.mayMissEntries', N'ru', N'Здесь могут быть не все прежние изменения этой ячейки. Проект переносили между версиями шаблона, и для части изменений нельзя точно сказать, к какой колонке они относятся. На число в ячейке это не влияет. Если нужного изменения нет, попросите администратора найти его в журнале изменений без фильтра по документу.'),
    (N'inspector.history.mayMissEntries', N'kz', N'Мұнда осы ұяшықтың бұрынғы өзгерістерінің бәрі болмауы мүмкін. Жоба үлгі нұсқалары арасында көшірілген, және кейбір өзгерістердің қай бағанға жататынын дәл айту мүмкін емес. Бұл ұяшықтағы санға әсер етпейді. Керек өзгеріс жоқ болса, әкімшіден оны өзгерістер журналынан құжат сүзгісінсіз табуды сұраңыз.'),
    (N'audit.mayMissEntries', N'ru', N'Здесь могут быть не все прежние изменения. Проект переносили между версиями шаблона, и для части изменений нельзя точно сказать, к какой колонке они относятся. На числа в документе это не влияет. Чтобы увидеть всё, очистите фильтр по документу; если на это нет права, попросите администратора.'),
    (N'audit.mayMissEntries', N'kz', N'Мұнда бұрынғы өзгерістердің бәрі болмауы мүмкін. Жоба үлгі нұсқалары арасында көшірілген, және кейбір өзгерістердің қай бағанға жататынын дәл айту мүмкін емес. Бұл құжаттағы сандарға әсер етпейді. Бәрін көру үшін құжат сүзгісін тазалаңыз; бұған құқығыңыз болмаса, әкімшіге жүгініңіз.'),
    (N'inspector.sheetHistoryMayMiss', N'ru', N'Здесь могут быть не все прежние изменения этого листа. Проект переносили между версиями шаблона, и для части изменений нельзя точно сказать, к какой колонке они относятся. На числа в листе это не влияет. Если нужного изменения нет, попросите администратора найти его в журнале изменений без фильтра по документу.'),
    (N'inspector.sheetHistoryMayMiss', N'kz', N'Мұнда осы парақтың бұрынғы өзгерістерінің бәрі болмауы мүмкін. Жоба үлгі нұсқалары арасында көшірілген, және кейбір өзгерістердің қай бағанға жататынын дәл айту мүмкін емес. Бұл парақтағы сандарға әсер етпейді. Керек өзгеріс жоқ болса, әкімшіден оны өзгерістер журналынан құжат сүзгісінсіз табуды сұраңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PE:cell-history ── кінець секції ──
-- PE:cell-history ── en: History комірки Q-17 — зміни з періоду-власника (lane/integ-cell-history-routed); ru/kz — seed/features/PE-cell-history.sql ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'inspector.history.ownerPeriodNote', N'en', N'Changed in {period} — the value is shared by all months of the year.', 1),
    (N'inspector.history.mayMissEntries', N'en', N'Some earlier changes of this cell may not be listed here. The project was moved between template versions, and for some changes it is not certain which column they belong to. The number in the cell is not affected. If a change you expect is missing, ask an administrator to look for it in the change log without a document filter.', 1),
    (N'audit.mayMissEntries', N'en', N'Some earlier changes may not be listed here. The project was moved between template versions, and for some changes it is not certain which column they belong to. The numbers of the document are not affected. To see everything, clear the document filter; if you may not do that, ask an administrator.', 1),
    (N'inspector.sheetHistoryMayMiss', N'en', N'Some earlier changes of this sheet may not be listed here. The project was moved between template versions, and for some changes it is not certain which column they belong to. The numbers in the sheet are not affected. If a change you expect is missing, ask an administrator to look for it in the change log without a document filter.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PE:cell-history ── кінець секції ──
