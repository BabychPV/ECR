-- RDS:bases -- F399: sources that start from a permit, a registry or the gas composition (kz to be checked)
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'rds.check.baseSource', N'ru', N'Выберите, с чего начинается источник: тип разрешения, таблица типа разрешения, реестр или уровень состава газа. Укажите только это.'),
    (N'rds.check.baseSource', N'kz', N'Дереккөз неден басталатынын таңдаңыз: рұқсат түрі, рұқсат түрінің кестесі, тізілім немесе газ құрамының деңгейі. Тек соны көрсетіңіз.'),
    (N'rds.check.baseMixed', N'ru', N'Источник описывает сразу два начала. Оставьте одно: таблицу шаблона, расчёт либо разрешение, реестр или состав газа.'),
    (N'rds.check.baseMixed', N'kz', N'Дереккөз бірден екі бастауды сипаттайды. Біреуін қалдырыңыз: үлгі кестесі, есептеу немесе рұқсат, тізілім не газ құрамы.'),
    (N'rds.check.baseDrafts', N'ru', N'Укажите, исключать черновики или показывать: отчёт не может решить это сам. Ответ действует и для разрешения или потока, которому принадлежит строка.'),
    (N'rds.check.baseDrafts', N'kz', N'Жарияланбаған жазбалар шығарылып тасталатынын не көрсетілетінін белгілеңіз: есеп мұны өзі шеше алмайды. Жауап жол тиесілі рұқсатқа немесе ағынға да қолданылады.'),
    (N'rds.check.baseDraftsShown', N'ru', N'Источник показывает черновики. После публикации набора их увидит каждый читатель его отчётов.'),
    (N'rds.check.baseDraftsShown', N'kz', N'Дереккөз жарияланбаған жазбаларды көрсетеді. Жинақ жарияланғаннан кейін оларды есептерінің әр оқырманы көреді.'),
    (N'rds.check.baseNotInForce', N'ru', N'Укажите, исключать недействующие строки или показывать: отчёт не может решить это сам. Ответ действует и для разрешения или потока, которому принадлежит строка.'),
    (N'rds.check.baseNotInForce', N'kz', N'Күші жоқ жолдар шығарылып тасталатынын не көрсетілетінін белгілеңіз: есеп мұны өзі шеше алмайды. Жауап жол тиесілі рұқсатқа немесе ағынға да қолданылады.'),
    (N'rds.check.baseInForceDay', N'ru', N'Недействующие строки исключаются, но не указано, на какой день. Выберите сегодня, дату или первый и последний день, первый не позже последнего.'),
    (N'rds.check.baseInForceDay', N'kz', N'Күші жоқ жолдар шығарылып тасталады, бірақ қай күнге екені көрсетілмеген. Бүгінді, күнді немесе бірінші және соңғы күнді таңдаңыз; біріншісі соңғысынан кеш болмауы керек.'),
    (N'rds.check.baseMonthBounds', N'ru', N'У этого источника нет месяца, поэтому месяцы не могут быть его границами: все строки исчезли бы. Очистите месяцы и ограничьте строки днями, когда они действуют.'),
    (N'rds.check.baseMonthBounds', N'kz', N'Бұл дереккөзде ай жоқ, сондықтан айлар оның шегі бола алмайды: барлық жолдар жоғалып кетер еді. Айларды тазалап, жолдарды күшінде болатын күндермен шектеңіз.'),
    (N'rds.check.baseMonthForm', N'ru', N'Строка на каждый месяц действия в этой версии недоступна. Выберите одну строку как есть и очистите месяцы.'),
    (N'rds.check.baseMonthForm', N'kz', N'Күшінде болатын әр айға бір жол бұл нұсқада қолжетімсіз. Сол күйіндегі бір жолды таңдап, айларды тазалаңыз.'),
    (N'rds.check.baseSucceeds', N'ru', N'Источник отмечен как продолжение источника {prev}, но источник без месяцев не может ни продолжать другой, ни быть продолженным. Уберите отметку продолжения.'),
    (N'rds.check.baseSucceeds', N'kz', N'Дереккөз {prev}-дереккөздің жалғасы деп белгіленген, бірақ айы жоқ дереккөз басқасын жалғастыра да, жалғастырыла да алмайды. Жалғасу белгісін алып тастаңыз.'),
    (N'rds.check.baseService', N'ru', N'Значение «{service}» берётся из документа, а у строк этого источника документа нет. Возьмите поле источника или оставьте колонку пустой.'),
    (N'rds.check.baseService', N'kz', N'«{service}» мәні құжаттан алынады, ал бұл дереккөздің жолдарында құжат жоқ. Дереккөздің өрісін алыңыз немесе бағанды бос қалдырыңыз.'),
    (N'rds.check.baseJoin', N'ru', N'Присоединению «{join}» нужен документ, а у строк этого источника его нет. Присоедините разрешение или реестр по полю строки, без «действует на конец периода».'),
    (N'rds.check.baseJoin', N'kz', N'«{join}» қосылуына құжат керек, ал бұл дереккөздің жолдарында ол жоқ. Рұқсатты немесе тізілімді жолдың өрісі бойынша, «кезең соңында күшінде» шартынсыз қосыңыз.'),
    (N'rds.check.baseNoProject', N'ru', N'Строки этого источника не относятся ни к проекту, ни к месяцу, у них нет отметки архива; статус 0 - черновик, 2 - действующая запись. Отчёт с отбором по проекту, месяцу или отметке архива их не покажет; чтобы увидеть их, уберите этот отбор.'),
    (N'rds.check.baseNoProject', N'kz', N'Бұл дереккөздің жолдары ешбір жобаға және ешбір айға жатпайды, оларда мұрағат белгісі жоқ; күйі: 0 - жарияланбаған, 2 - белсенді. Жоба, ай немесе мұрағат белгісі бойынша сүзетін есеп оларды көрсетпейді; көру үшін сол сүзгіні алып тастаңыз.'),
    (N'rds.check.baseNotBuilt', N'ru', N'Эта версия ещё не умеет читать строки источника, который начинается с таблицы разрешения, реестра или состава газа. Черновик может хранить такой источник до следующего обновления; чтобы опубликовать или просмотреть набор сейчас, уберите его.'),
    (N'rds.check.baseNotBuilt', N'kz', N'Бұл нұсқа рұқсат кестесінен, тізілімнен немесе газ құрамынан басталатын дереккөздің жолдарын әлі оқи алмайды. Жарияланбаған нұсқа мұндай дереккөзді келесі жаңартуға дейін сақтай алады; жинақты қазір жариялау немесе қарау үшін оны алып тастаңыз.'),
    (N'rds.check.joinTargetMissing', N'ru', N'Присоединению «{join}» присоединять нечего. Проверьте код, опубликован ли тип разрешения и можете ли вы просматривать эти записи, затем проверьте набор снова.'),
    (N'rds.check.joinTargetMissing', N'kz', N'«{join}» қосылуына қосатын жазба жоқ. Кодты, рұқсат түрінің жарияланғанын және бұл жазбаларды көре алатыныңызды тексеріп, жинақты қайта тексеріңіз.'),
    (N'rds.check.permitViewShared', N'ru', N'Код типа разрешения «{type}» или его таблицы отличается от другого только знаками, которых не может быть в имени представления, поэтому строки могли бы оказаться чужими. Дайте одному из типов или таблиц разрешения другой код и проверьте набор снова.'),
    (N'rds.check.permitViewShared', N'kz', N'«{type}» рұқсат түрінің немесе оның кестесінің коды басқасынан тек көрініс атауында болмайтын таңбалармен ерекшеленеді, сондықтан жолдар басқа түрдікі болуы мүмкін. Рұқсат түрлерінің немесе кестелерінің біріне басқа код беріп, жинақты қайта тексеріңіз.'),
    (N'rds.check.permitTypeMissing', N'ru', N'Строк типа разрешения «{type}» для чтения нет. Проверьте код, опубликован ли тип и можете ли вы просматривать его разрешения, затем проверьте набор снова.'),
    (N'rds.check.permitTypeMissing', N'kz', N'«{type}» рұқсат түрінің оқылатын жолдары жоқ. Кодты, түрдің жарияланғанын және оның рұқсаттарын көре алатыныңызды тексеріп, жинақты қайта тексеріңіз.'),
    (N'reportDatasets.shape.permit', N'ru', N'Разрешение'),
    (N'reportDatasets.shape.permit', N'kz', N'Рұқсат'),
    (N'reportDatasets.shape.permitTable', N'ru', N'Таблица разрешения'),
    (N'reportDatasets.shape.permitTable', N'kz', N'Рұқсат кестесі'),
    (N'reportDatasets.shape.registry', N'ru', N'Реестр'),
    (N'reportDatasets.shape.registry', N'kz', N'Тізілім'),
    (N'reportDatasets.shape.gasComposition', N'ru', N'Состав газа'),
    (N'reportDatasets.shape.gasComposition', N'kz', N'Газ құрамы'),
    (N'reportDatasets.gasLevel.flow', N'ru', N'поток'),
    (N'reportDatasets.gasLevel.flow', N'kz', N'ағын'),
    (N'reportDatasets.gasLevel.variant', N'ru', N'вариант'),
    (N'reportDatasets.gasLevel.variant', N'kz', N'нұсқа'),
    (N'reportDatasets.gasLevel.component', N'ru', N'компонент'),
    (N'reportDatasets.gasLevel.component', N'kz', N'компонент')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'rds.check.baseSource', N'en', N'Choose what the source starts from: a permit type, a table of a permit type, a registry or a level of the gas composition. Name only that.', 1),
    (N'rds.check.baseMixed', N'en', N'The source describes two starts at once. Keep one: a template table, a calculation, or a permit, a registry or the gas composition.', 1),
    (N'rds.check.baseDrafts', N'en', N'Say whether drafts are left out or shown: the report cannot guess it. The answer applies to the permit or flow a row belongs to as well.', 1),
    (N'rds.check.baseDraftsShown', N'en', N'The source shows drafts. Once the dataset is published, every reader of its reports sees them.', 1),
    (N'rds.check.baseNotInForce', N'en', N'Say whether rows not in force are left out or shown: the report cannot guess it. The answer applies to the permit or flow a row belongs to as well.', 1),
    (N'rds.check.baseInForceDay', N'en', N'Rows not in force are left out, but it is not said on which day. Choose today, a date, or a first and a last day, the first not later than the last.', 1),
    (N'rds.check.baseMonthBounds', N'en', N'This source has no month, so months cannot be its bounds: all its rows would vanish. Clear the months and limit the rows by the days they are in force.', 1),
    (N'rds.check.baseMonthForm', N'en', N'One row for every month in force is not available in this version. Choose one row as it is and clear the months.', 1),
    (N'rds.check.baseSucceeds', N'en', N'The source is marked as continuing source {prev}, but a source without months can neither continue another nor be continued. Clear "continues".', 1),
    (N'rds.check.baseService', N'en', N'The value "{service}" comes from a document, and the rows of this source have none. Take a field of the source or leave the column empty.', 1),
    (N'rds.check.baseJoin', N'en', N'Join "{join}" needs a document, and the rows of this source have none. Join a permit or a registry by a field of the row, without "valid at the end of the period".', 1),
    (N'rds.check.baseNoProject', N'en', N'The rows of this source belong to no project and no month and have no archive mark; their status is 0 for a draft and 2 for an active entry. A report that filters by project, month or archive mark does not show them; to see them, leave that filter out.', 1),
    (N'rds.check.baseNotBuilt', N'en', N'This version cannot read the rows of a source that starts from a table of a permit, a registry or the gas composition yet. A draft may keep such a source until the next update; to publish or preview now, remove it.', 1),
    (N'rds.check.joinTargetMissing', N'en', N'Join "{join}" has no entries to join. Check the code, that the permit type is published, and that you may view the entries; then check the dataset again.', 1),
    (N'rds.check.permitViewShared', N'en', N'The code of permit type "{type}" or of its table differs from another one only in signs that the name of a view cannot have, so its rows could be those of the other. Give one of the permit types or tables another code, then check the dataset again.', 1),
    (N'rds.check.permitTypeMissing', N'en', N'There are no rows of permit type "{type}" to read. Check the code, that the type is published, and that you may view its permits; then check the dataset again.', 1),
    (N'reportDatasets.shape.permit', N'en', N'Permit', 1),
    (N'reportDatasets.shape.permitTable', N'en', N'Table of a permit', 1),
    (N'reportDatasets.shape.registry', N'en', N'Registry', 1),
    (N'reportDatasets.shape.gasComposition', N'en', N'Gas composition', 1),
    (N'reportDatasets.gasLevel.flow', N'en', N'flow', 1),
    (N'reportDatasets.gasLevel.variant', N'en', N'variant', 1),
    (N'reportDatasets.gasLevel.component', N'en', N'component', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- RDS:bases -- end --
