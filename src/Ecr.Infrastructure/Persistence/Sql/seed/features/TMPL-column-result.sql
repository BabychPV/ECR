-- TMPL:column-result ── ru/kz: which result of a methodology a month column shows; en - below ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'columns.result', N'ru', N'Показывает результат'),
    (N'columns.result', N'kz', N'Нәтижені көрсетеді'),
    (N'columns.result.hint', N'ru', N'Какой результат методики стоит здесь. Можно ввести и имя, которого пока нет ни в одной методике.'),
    (N'columns.result.hint', N'kz', N'Мұнда әдістеменің қай нәтижесі тұрады. Әлі ешбір әдістемеде жоқ атауды да енгізуге болады.'),
    (N'columns.result.notChosen', N'ru', N'Не выбран'),
    (N'columns.result.notChosen', N'kz', N'Таңдалмаған'),
    (N'columns.result.byCode', N'ru', N'По коду столбца: {result}'),
    (N'columns.result.byCode', N'kz', N'Баған коды бойынша: {result}'),
    (N'columns.result.monthFirst', N'ru', N'Сначала выберите месяц'),
    (N'columns.result.monthFirst', N'kz', N'Алдымен айды таңдаңыз'),
    (N'columns.result.none', N'ru', N'Результат не выбран, поэтому столбец останется пустым. Выберите результат.'),
    (N'columns.result.none', N'kz', N'Нәтиже таңдалмаған, сондықтан баған бос қалады. Нәтижені таңдаңыз.'),
    (N'columns.result.unknown', N'ru', N'Ни одна опубликованная методика не имеет результата «{result}» для этой таблицы. Столбец останется пустым, пока такую методику не опубликуют.'),
    (N'columns.result.unknown', N'kz', N'Жарияланған әдістемелердің ешқайсысында бұл кесте үшін «{result}» нәтижесі жоқ. Мұндай әдістеме жарияланғанша баған бос қалады.'),
    (N'columns.result.connects', N'ru', N'При публикации этой версии столбец сам подключится к методике «{methodology}».'),
    (N'columns.result.connects', N'kz', N'Бұл нұсқа жарияланғанда баған «{methodology}» әдістемесіне өзі қосылады.'),
    (N'columns.result.several', N'ru', N'Результат «{result}» есть в нескольких методиках: {methodologies}. Столбец сам не подключится: после публикации откройте нужную методику и нажмите «Добавить привязку».'),
    (N'columns.result.several', N'kz', N'«{result}» нәтижесі бірнеше әдістемеде бар: {methodologies}. Баған өзі қосылмайды: жариялаудан кейін қажетті әдістемені ашып, «Байланыстыру қосу» түймесін басыңыз.'),
    (N'columns.result.taken', N'ru', N'{month}: «{result}» уже показывает столбец «{column}». Сначала уберите его там или выберите другой результат.'),
    (N'columns.result.taken', N'kz', N'{month}: «{result}» нәтижесін «{column}» бағаны көрсетіп тұр. Алдымен оны сол жерден алып тастаңыз немесе басқа нәтижені таңдаңыз.'),
    (N'columns.result.group', N'ru', N'В группе «{group}» есть другие месячные столбцы ({count}): {months}.'),
    (N'columns.result.group', N'kz', N'«{group}» тобында басқа айлық бағандар бар ({count}): {months}.'),
    (N'columns.result.groupSet', N'ru', N'Задать им тот же результат'),
    (N'columns.result.groupSet', N'kz', N'Оларға сол нәтижені беру'),
    (N'columns.result.groupChosen', N'ru', N'При сохранении получат тот же результат'),
    (N'columns.result.groupChosen', N'kz', N'Сақтағанда сол нәтижені алады'),
    (N'err.ECR-TMPL-0422.resultNeedsMonthColumn', N'ru', N'Столбец «{columnCode}» не может показывать выбранный результат. Это может только расчётный столбец с месяцем в таблице с месяцами в столбцах. Сначала задайте тип и месяц столбца.'),
    (N'err.ECR-TMPL-0422.resultNeedsMonthColumn', N'kz', N'«{columnCode}» бағаны таңдалған нәтижені көрсете алмайды. Мұны тек айлары бағандарда тұрған кестедегі, айы бар есептелетін баған істей алады. Алдымен бағанның түрі мен айын белгілеңіз.'),
    (N'err.ECR-TMPL-0422.resultGroupRepeatsMonth', N'ru', N'В группе заголовка столбца «{columnCode}» несколько столбцов одного месяца, поэтому они не могут показывать один результат. Выберите результат для каждого столбца.'),
    (N'err.ECR-TMPL-0422.resultGroupRepeatsMonth', N'kz', N'«{columnCode}» бағаны тақырыбының тобында бір айдың бірнеше бағаны бар, сондықтан олардың бәрі бір нәтижені көрсете алмайды. Әр баған үшін нәтижені бөлек таңдаңыз.'),
    (N'err.ECR-TMPL-0422.resultIsColumnCode', N'ru', N'В таблице уже есть столбец с кодом {result}: он и показывает этот результат. Выберите другой результат.'),
    (N'err.ECR-TMPL-0422.resultIsColumnCode', N'kz', N'Кестеде коды {result} баған бар: бұл нәтижені сол көрсетеді. Басқа нәтижені таңдаңыз.'),
    (N'err.ECR-TMPL-0422.resultMonthTaken', N'ru', N'Результат {result} за месяц {month} уже показывает столбец «{columnCode}». Сначала уберите его там или выберите другой результат.'),
    (N'err.ECR-TMPL-0422.resultMonthTaken', N'kz', N'{month}-айдың {result} нәтижесін «{columnCode}» бағаны көрсетіп тұр. Алдымен оны сол жерден алып тастаңыз немесе басқа нәтижені таңдаңыз.'),
    (N'err.ECR-TMPL-0422.resultBoundByPerson', N'ru', N'Столбец «{columnCode}» привязан вручную к результату {result} методики «{methodology}»: у привязки есть условие по строкам или она выключена. Откройте методику и уберите условие, а выключенную привязку включите. Затем выберите результат снова.'),
    (N'err.ECR-TMPL-0422.resultBoundByPerson', N'kz', N'«{columnCode}» бағаны «{methodology}» әдістемесінің {result} нәтижесіне қолмен байланыстырылған: байланыстың жолдар бойынша шарты бар немесе ол өшірілген. Әдістемені ашып, шартты алып тастаңыз, ал өшірілген байланысты қосыңыз. Содан кейін нәтижені қайта таңдаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- TMPL:column-result ── кінець секції ──
-- TMPL:column-result ── en; ru/kz - above ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'columns.result', N'en', N'Shows result', 1),
    (N'columns.result.hint', N'en', N'Which result of a methodology stands here. You can also type a name that no methodology has yet.', 1),
    (N'columns.result.notChosen', N'en', N'Not chosen', 1),
    (N'columns.result.byCode', N'en', N'By the code of the column: {result}', 1),
    (N'columns.result.monthFirst', N'en', N'Choose a month first', 1),
    (N'columns.result.none', N'en', N'No result is chosen, so the column stays empty. Choose a result.', 1),
    (N'columns.result.unknown', N'en', N'No published methodology has the result “{result}” for this table. The column stays empty until such a methodology is published.', 1),
    (N'columns.result.connects', N'en', N'When this version is published, the column is connected to “{methodology}” by itself.', 1),
    (N'columns.result.several', N'en', N'Several methodologies have the result “{result}”: {methodologies}. The column is not connected by itself: after the publication, open the right methodology and press “Add binding”.', 1),
    (N'columns.result.taken', N'en', N'{month}: “{result}” is already shown by the column “{column}”. Clear it there first or choose another result.', 1),
    (N'columns.result.group', N'en', N'The group “{group}” has other month columns ({count}): {months}.', 1),
    (N'columns.result.groupSet', N'en', N'Set the same result for them', 1),
    (N'columns.result.groupChosen', N'en', N'They get the same result when you save', 1),
    (N'err.ECR-TMPL-0422.resultNeedsMonthColumn', N'en', N'Column "{columnCode}" cannot show a chosen result. Only a calculated column with a month can, in a table with months in columns. Set the type and the month of the column first.', 1),
    (N'err.ECR-TMPL-0422.resultGroupRepeatsMonth', N'en', N'The header group of column "{columnCode}" has several columns of one month, so they cannot all show one result. Choose the result for each column.', 1),
    (N'err.ECR-TMPL-0422.resultIsColumnCode', N'en', N'The table already has a column with the code {result}: that column shows the result. Choose another result.', 1),
    (N'err.ECR-TMPL-0422.resultMonthTaken', N'en', N'Result {result} for month {month} is already shown by column "{columnCode}". Clear it there first or choose another result.', 1),
    (N'err.ECR-TMPL-0422.resultBoundByPerson', N'en', N'Column "{columnCode}" is bound by hand to result {result} of the methodology “{methodology}”: the binding has a row condition or is switched off. Open the methodology and remove the condition, or switch the binding on. Then choose the result again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- TMPL:column-result ── кінець секції ──
