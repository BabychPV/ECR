-- RDS:bases-tables (F448): a source may start from a table of a permit or a registry.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'reportDatasets.base.gasLevel', N'en', N'One row is', 1),
    (N'rds.check.gasMissing', N'en', N'There is no gas composition to read. Check that it is set up on the page "Gas composition" and that you may view its registries; then check the dataset again.', 1),
    (N'rds.check.registryMissing', N'en', N'There are no entries of registry "{registry}" to read. Check the code and that you may view the registry; then check the dataset again.', 1),
    (N'reportDatasets.base.rows', N'en', N'Rows taken', 1),
    (N'reportDatasets.base.apply', N'en', N'Apply', 1),
    (N'reportDatasets.base.drafts', N'en', N'Drafts', 1),
    (N'reportDatasets.base.notInForce', N'en', N'Not in force', 1),
    (N'reportDatasets.base.ofPermitToo', N'en', N'Asked about the row and about its permit.', 1),
    (N'reportDatasets.base.choose', N'en', N'Choose', 1),
    (N'reportDatasets.base.leaveOut', N'en', N'Leave out', 1),
    (N'reportDatasets.base.show', N'en', N'Show', 1),
    (N'reportDatasets.base.day', N'en', N'In force on', 1),
    (N'reportDatasets.base.today', N'en', N'The day of the report (today)', 1),
    (N'reportDatasets.base.onDate', N'en', N'A date', 1),
    (N'reportDatasets.base.inRange', N'en', N'At least one day of a range', 1),
    (N'reportDatasets.base.date', N'en', N'Date', 1),
    (N'reportDatasets.base.from', N'en', N'First day', 1),
    (N'reportDatasets.base.to', N'en', N'Last day', 1),
    (N'reportDatasets.base.reversed', N'en', N'The last day is before the first one.', 1),
    (N'reportDatasets.base.noMonths', N'en', N'No months: these rows belong to no document.', 1),
    (N'reportDatasets.base.viewMissing', N'en', N'There are no rows to read by these codes. Check the codes, that the permit type is published, and that you may view its entries; then try again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'reportDatasets.base.gasLevel', N'ru', N'Одна строка – это'),
    (N'rds.check.gasMissing', N'ru', N'Состава газа для чтения нет. Проверьте, что он заведён на странице «Состав газа» и что вы можете просматривать его реестры; затем снова проверьте набор.'),
    (N'rds.check.registryMissing', N'ru', N'Записей реестра «{registry}» для чтения нет. Проверьте код и можете ли вы просматривать этот реестр, затем проверьте набор снова.'),
    (N'reportDatasets.base.gasLevel', N'kz', N'Бір жол – бұл'),
    (N'rds.check.gasMissing', N'kz', N'Оқылатын газ құрамы жоқ. Оның «Газ құрамы» бетінде енгізілгенін және сіз оның тізілімдерін көре алатыныңызды тексеріңіз; содан кейін жинақты қайта тексеріңіз.'),
    (N'rds.check.registryMissing', N'kz', N'«{registry}» тізілімінің оқылатын жазбалары жоқ. Кодты және бұл тізілімді көре алатыныңызды тексеріп, жинақты қайта тексеріңіз.'),
    (N'reportDatasets.base.apply', N'ru', N'Применить'),
    (N'reportDatasets.base.apply', N'kz', N'Қолдану'),
    (N'reportDatasets.base.rows', N'ru', N'Какие строки'),
    (N'reportDatasets.base.rows', N'kz', N'Қай жолдар'),
    (N'reportDatasets.base.drafts', N'ru', N'Черновики'),
    (N'reportDatasets.base.drafts', N'kz', N'Жарияланбағандар'),
    (N'reportDatasets.base.notInForce', N'ru', N'Не действующие'),
    (N'reportDatasets.base.notInForce', N'kz', N'Күшінде еместер'),
    (N'reportDatasets.base.ofPermitToo', N'ru', N'Касается и строки, и её разрешения.'),
    (N'reportDatasets.base.ofPermitToo', N'kz', N'Жолға да, оның рұқсатына да қатысты.'),
    (N'reportDatasets.base.choose', N'ru', N'Выберите'),
    (N'reportDatasets.base.choose', N'kz', N'Таңдаңыз'),
    (N'reportDatasets.base.leaveOut', N'ru', N'Не показывать'),
    (N'reportDatasets.base.leaveOut', N'kz', N'Көрсетпеу'),
    (N'reportDatasets.base.show', N'ru', N'Показывать'),
    (N'reportDatasets.base.show', N'kz', N'Көрсету'),
    (N'reportDatasets.base.day', N'ru', N'Действует на'),
    (N'reportDatasets.base.day', N'kz', N'Күшінде болатын күн'),
    (N'reportDatasets.base.today', N'ru', N'День отчёта (сегодня)'),
    (N'reportDatasets.base.today', N'kz', N'Есеп күні (бүгін)'),
    (N'reportDatasets.base.onDate', N'ru', N'Дату'),
    (N'reportDatasets.base.onDate', N'kz', N'Белгілі бір күн'),
    (N'reportDatasets.base.inRange', N'ru', N'Хотя бы один день промежутка'),
    (N'reportDatasets.base.inRange', N'kz', N'Аралықтың кемінде бір күні'),
    (N'reportDatasets.base.date', N'ru', N'Дата'),
    (N'reportDatasets.base.date', N'kz', N'Күні'),
    (N'reportDatasets.base.from', N'ru', N'Первый день'),
    (N'reportDatasets.base.from', N'kz', N'Бірінші күн'),
    (N'reportDatasets.base.to', N'ru', N'Последний день'),
    (N'reportDatasets.base.to', N'kz', N'Соңғы күн'),
    (N'reportDatasets.base.reversed', N'ru', N'Последний день раньше первого.'),
    (N'reportDatasets.base.reversed', N'kz', N'Соңғы күн біріншісінен ерте.'),
    (N'reportDatasets.base.noMonths', N'ru', N'Без месяцев: эти строки не относятся к документу.'),
    (N'reportDatasets.base.noMonths', N'kz', N'Айларсыз: бұл жолдар құжатқа жатпайды.'),
    (N'reportDatasets.base.viewMissing', N'ru', N'По этим кодам читать нечего. Проверьте коды, опубликован ли тип разрешения и можете ли вы просматривать его записи, затем повторите.'),
    (N'reportDatasets.base.viewMissing', N'kz', N'Бұл кодтар бойынша оқитын жол жоқ. Кодтарды, рұқсат түрінің жарияланғанын және жазбаларын көре алатыныңызды тексеріп, қайталаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'rds.check.baseNotBuilt', N'en',
     N'This version cannot read the rows of a source that starts from a table of a permit, a registry or the gas composition yet. A draft may keep such a source until the next update; to publish or preview now, remove it.',
     N'The columns of a source that starts from a permit, a registry or the gas composition are asked for by what it starts from. Choose it in the source.'),
    (N'rds.check.baseNotBuilt', N'ru',
     N'Эта версия ещё не умеет читать строки источника, который начинается с таблицы разрешения, реестра или состава газа. Черновик может хранить такой источник до следующего обновления; чтобы опубликовать или просмотреть набор сейчас, уберите его.',
     N'Столбцы источника, который начинается с разрешения, реестра или состава газа, запрашиваются по тому, с чего он начинается. Выберите это в источнике.'),
    (N'rds.check.baseNotBuilt', N'kz',
     N'Бұл нұсқа рұқсат кестесінен, тізілімнен немесе газ құрамынан басталатын дереккөздің жолдарын әлі оқи алмайды. Жарияланбаған нұсқа мұндай дереккөзді келесі жаңартуға дейін сақтай алады; жинақты қазір жариялау немесе қарау үшін оны алып тастаңыз.',
     N'Рұқсаттан, тізілімнен немесе газ құрамынан басталатын дереккөздің бағандары оның неден басталатыны бойынша сұралады. Оны дереккөзден таңдаңыз.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
