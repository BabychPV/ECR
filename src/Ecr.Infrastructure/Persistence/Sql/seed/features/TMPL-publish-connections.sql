-- TMPL:publish-connections ── ru/kz: what the publication of a template version connects to the methodologies; en - below ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'templates.connections.title', N'ru', N'Столбцы с расчётными результатами'),
    (N'templates.connections.title', N'kz', N'Есептелген нәтижелер бағандары'),
    (N'templates.connections.willConnect', N'ru', N'Будут подключены к методикам: {count}'),
    (N'templates.connections.willConnect', N'kz', N'Әдістемелерге қосылады: {count}'),
    (N'templates.connections.connected', N'ru', N'Подключены к методикам: {count}'),
    (N'templates.connections.connected', N'kz', N'Әдістемелерге қосылды: {count}'),
    (N'templates.connections.connectedLine', N'ru', N'{table}: {methodology} (столбцов: {count})'),
    (N'templates.connections.connectedLine', N'kz', N'{table}: {methodology} (бағандар: {count})'),
    (N'templates.connections.left', N'ru', N'Останутся пустыми: {count}'),
    (N'templates.connections.left', N'kz', N'Бос қалады: {count}'),
    (N'templates.connections.more', N'ru', N'и ещё {count}'),
    (N'templates.connections.more', N'kz', N'және тағы {count}'),
    (N'templates.connections.later', N'ru', N'Когда эту версию использует проект, ночная проверка показывает эти столбцы здесь:'),
    (N'templates.connections.later', N'kz', N'Бұл нұсқаны жоба пайдаланғанда, түнгі тексеру осы бағандарды мына жерде көрсетеді:'),
    (N'templates.connections.failed', N'ru', N'Не удалось проверить, какие столбцы будут подключены к методикам. Публиковать можно: результат будет показан после публикации.'),
    (N'templates.connections.failed', N'kz', N'Қай бағандар әдістемелерге қосылатынын тексеру мүмкін болмады. Жариялай беруге болады: нәтиже жариялаудан кейін көрсетіледі.'),
    (N'templates.connections.noResult', N'ru', N'Ни одна опубликованная методика не даёт результат для этих столбцов. Опубликуйте методику, которая рассчитывает эту таблицу и имеет такой результат: она их подключит.'),
    (N'templates.connections.noResult', N'kz', N'Жарияланған әдістемелердің ешқайсысы бұл бағандарға нәтиже бермейді. Осы кестені есептейтін және сондай нәтижесі бар әдістемені жариялаңыз: ол бағандарды қосады.'),
    (N'templates.connections.severalResults', N'ru', N'Подходит несколько результатов, поэтому ни один не выбран: {methodologies}. Откройте нужную методику и нажмите «Добавить привязку».'),
    (N'templates.connections.severalResults', N'kz', N'Бірнеше нәтиже сәйкес келеді, сондықтан ешқайсысы таңдалмады: {methodologies}. Қажетті әдістемені ашып, «Байланыстыру қосу» түймесін басыңыз.'),
    (N'templates.connections.switchedOff', N'ru', N'Привязка этих столбцов выключена человеком. Чтобы они заполнялись, включите её в привязках методики.'),
    (N'templates.connections.switchedOff', N'kz', N'Бұл бағандардың байланыстыруын адам өшірген. Олар толтырылуы үшін әдістеменің байланыстыруларында оны қосыңыз.'),
    (N'templates.connections.changedByPerson', N'ru', N'В более ранней версии эти столбцы были привязаны иначе, например с условием. Откройте методику и нажмите «Добавить привязку»: {methodologies}.'),
    (N'templates.connections.changedByPerson', N'kz', N'Бұрынғы нұсқада бұл бағандар басқаша, мысалы шартпен, байланыстырылған. Әдістемені ашып, «Байланыстыру қосу» түймесін басыңыз: {methodologies}.'),
    (N'templates.connections.severalTemplates', N'ru', N'Таблица с таким кодом есть в нескольких шаблонах, а скрипт не указывает, какая нужна: {methodologies}. Укажите в скрипте шаблон перед таблицей и опубликуйте методику.'),
    (N'templates.connections.severalTemplates', N'kz', N'Мұндай коды бар кесте бірнеше үлгіде бар, ал скрипт қайсысы керегін көрсетпейді: {methodologies}. Скриптте кестенің алдында үлгіні көрсетіп, әдістемені жариялаңыз.'),
    (N'templates.connections.yearColumn', N'ru', N'В этих столбцах одно значение на весь год, а результат относится к месяцу. В новом черновике выберите для столбца месяц.'),
    (N'templates.connections.yearColumn', N'kz', N'Бұл бағандарда бүкіл жылға бір мән бар, ал нәтиже айға тиесілі. Жаңа нобайда баған үшін айды таңдаңыз.'),
    (N'templates.connections.cycle', N'ru', N'С этой методикой документы читали бы собственные результаты: {methodologies}. Измените то, что читает методика, и опубликуйте её.'),
    (N'templates.connections.cycle', N'kz', N'Бұл әдістемемен құжаттар өз нәтижелерін оқыр еді: {methodologies}. Әдістеме оқитын деректерді өзгертіп, оны жариялаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- TMPL:publish-connections ── кінець секції ──
-- TMPL:publish-connections ── en; ru/kz - above ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'templates.connections.title', N'en', N'Columns with calculated results', 1),
    (N'templates.connections.willConnect', N'en', N'Will be connected to methodologies: {count}', 1),
    (N'templates.connections.connected', N'en', N'Connected to methodologies: {count}', 1),
    (N'templates.connections.connectedLine', N'en', N'{table}: {methodology} (columns: {count})', 1),
    (N'templates.connections.left', N'en', N'Stay empty: {count}', 1),
    (N'templates.connections.more', N'en', N'and {count} more', 1),
    (N'templates.connections.later', N'en', N'When a project uses this version, the nightly check lists these columns here:', 1),
    (N'templates.connections.failed', N'en', N'It could not be checked which columns will be connected to methodologies. You can still publish: the result is shown afterwards.', 1),
    (N'templates.connections.noResult', N'en', N'No published methodology gives a result for these columns. Publish a methodology that calculates this table and has such a result: it connects them.', 1),
    (N'templates.connections.severalResults', N'en', N'Several results fit, so none was chosen: {methodologies}. Open the right methodology and press “Add binding”.', 1),
    (N'templates.connections.switchedOff', N'en', N'Somebody switched the binding of these columns off. To fill them, switch it on in the bindings of the methodology.', 1),
    (N'templates.connections.changedByPerson', N'en', N'In an earlier version somebody bound these columns in another way, for example with a condition. Open the methodology and press “Add binding”: {methodologies}.', 1),
    (N'templates.connections.severalTemplates', N'en', N'Several templates have a table with this code, and the script does not say which one it means: {methodologies}. Write the template before the table in the script and publish the methodology.', 1),
    (N'templates.connections.yearColumn', N'en', N'These columns have one value for the whole year, but the result belongs to a month. In a new draft, choose a month for the column.', 1),
    (N'templates.connections.cycle', N'en', N'With this methodology the documents would read their own results: {methodologies}. Change what the methodology reads and publish it.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- TMPL:publish-connections ── кінець секції ──
