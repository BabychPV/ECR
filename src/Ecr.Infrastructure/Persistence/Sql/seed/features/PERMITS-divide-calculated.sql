-- F200: a calculated number divided between the permits of its month: the page, the refusals, the finding.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'validation.permit.partsOutOfDate', N'ru', N'{month} ({column}): вычисленное число разделили между разрешениями, а потом оно изменилось: части дают {entered}, число равно {calculated}. Отчёт целиком учитывает его для {permit}, действующего в конце месяца. Откройте ячейку и разделите число заново.'),
    (N'validation.permit.partsOutOfDate', N'kz', N'{month} ({column}): есептелген сан рұқсаттар арасында бөлінген, кейін ол өзгерді: бөліктер {entered} береді, сан {calculated} тең. Есеп оны ай соңында жарамды {permit} рұқсатына толығымен есептейді. Ұяшықты ашып, санды қайта бөліңіз.'),
    (N'validation.permit.splitDiffers', N'ru', N'{month} ({column}): месяц разделён между разрешениями {permits}; число равно {number}, его части дают {entered}, разница {difference}. Откройте ячейку и разделите число заново, чтобы части давали его точно; до этого подача заблокирована.'),
    (N'validation.permit.splitDiffers', N'kz', N'{month} ({column}): ай {permits} рұқсаттары арасында бөлінген; сан {number} тең, оның бөліктері {entered} береді, айырма {difference}. Ұяшықты ашып, бөліктер санды дәл беретіндей етіп қайта бөліңіз; оған дейін тапсыру бұғатталған.'),
    (N'err.ECR-REQ-0422.permitPartsSum', N'ru', N'Не сохранено: за {month} части дают {entered}, вычисленное число равно {calculated}, разница {difference}. Измените части так, чтобы вместе они давали вычисленное число.'),
    (N'err.ECR-REQ-0422.permitPartsSum', N'kz', N'Сақталмады: {month} үшін бөліктер {entered} береді, есептелген сан {calculated} тең, айырма {difference}. Бөліктерді бірге есептелген санды беретіндей өзгертіңіз.'),
    (N'err.ECR-REQ-0422.permitPartsIncomplete', N'ru', N'Не сохранено: вычисленное число делится только целиком, а {month} делят разрешения: {count}. Введите часть каждого разрешения или очистите все части, чтобы число осталось неразделённым.'),
    (N'err.ECR-REQ-0422.permitPartsIncomplete', N'kz', N'Сақталмады: есептелген сан тек толығымен бөлінеді, ал {month} айын {count} рұқсат бөліседі. Әр рұқсаттың бөлігін енгізіңіз немесе сан бөлінбей қалуы үшін барлық бөліктерді тазалаңыз.'),
    (N'err.ECR-REQ-0422.permitPartsSeveralResults', N'ru', N'Не сохранено: за {month} это число складывается из нескольких результатов методики, и его части не относились бы ни к одному из них. Очистите все части, чтобы число осталось целым.'),
    (N'err.ECR-REQ-0422.permitPartsSeveralResults', N'kz', N'Сақталмады: {month} үшін бұл сан әдістеменің бірнеше нәтижесінен құралады, оның бөліктері олардың ешқайсысына тиесілі болмас еді. Сан бүтін қалуы үшін барлық бөліктерді тазалаңыз.'),
    (N'err.ECR-REQ-0422.permitPartsPlaceUnknown', N'ru', N'Не сохранено: число за {month} вычислили до того, как система стала запоминать таблицу результата, и отчёт не нашёл бы его строку. Пересчитайте период и разделите число ещё раз.'),
    (N'err.ECR-REQ-0422.permitPartsPlaceUnknown', N'kz', N'Сақталмады: {month} саны жүйе нәтиженің кестесін сақтай бастағанға дейін есептелген, есеп оның жолын таппас еді. Кезеңді қайта есептеп, санды қайта бөліңіз.'),
    (N'permits.history.placeUnknown', N'ru', N'Это число пока нельзя разделить: его вычислили до того, как система стала запоминать таблицу результата, и отчёт не нашёл бы его строку. Пересчитайте период, затем разделите число между разрешениями.'),
    (N'permits.history.placeUnknown', N'kz', N'Бұл санды әзірге бөлуге болмайды: ол жүйе нәтиженің кестесін сақтай бастағанға дейін есептелген, есеп оның жолын таппас еді. Кезеңді қайта есептеп, содан кейін санды рұқсаттар арасында бөліңіз.'),
    (N'permits.divide.open', N'ru', N'Разделить между разрешениями'),
    (N'permits.divide.open', N'kz', N'Рұқсаттар арасында бөлу'),
    (N'permits.divide.noRight', N'ru', N'Разделить это число нельзя: у вас нет права изменять эту ячейку, или она закрыта для изменений. Обратитесь к владельцу документа.'),
    (N'permits.divide.noRight', N'kz', N'Бұл санды бөлуге болмайды: сізде бұл ұяшықты өзгерту құқығы жоқ немесе ол өзгерістер үшін жабық. Құжат иесіне хабарласыңыз.'),
    (N'permits.divide.change', N'ru', N'Изменить части'),
    (N'permits.divide.change', N'kz', N'Бөліктерді өзгерту'),
    (N'permits.divide.again', N'ru', N'Разделить заново'),
    (N'permits.divide.again', N'kz', N'Қайта бөлу'),
    (N'permits.divide.why', N'ru', N'Это число вычисляется, а разрешение сменилось в месяце {month}. Пока оно не разделено, отчёт целиком учитывает его для {permit}, действующего на {date}.'),
    (N'permits.divide.why', N'kz', N'Бұл сан есептеледі, ал рұқсат {month} айында ауысты. Ол бөлінгенше есеп оны {date} күні жарамды {permit} рұқсатына толығымен есептейді.'),
    (N'permits.divide.divided', N'ru', N'{month}: вычисленное число разделено между разрешениями так, как введено.'),
    (N'permits.divide.divided', N'kz', N'{month}: есептелген сан рұқсаттар арасында енгізілгендей бөлінген.'),
    (N'permits.divide.outOfDate', N'ru', N'{month}: число изменилось после разделения. Части дают {entered}, число равно {number}. Пока вы не разделите его заново, отчёт целиком учитывает его для {permit}, действующего на {date}.'),
    (N'permits.divide.outOfDate', N'kz', N'{month}: сан бөлінгеннен кейін өзгерді. Бөліктер {entered} береді, сан {number} тең. Қайта бөлгенше есеп оны {date} күні жарамды {permit} рұқсатына толығымен есептейді.'),
    (N'permits.divide.number', N'ru', N'Вычисленное число: {value}'),
    (N'permits.divide.number', N'kz', N'Есептелген сан: {value}'),
    (N'permits.divide.difference', N'ru', N'Части дают {entered}, вычисленное число равно {number}. Осталось разделить: {difference}.'),
    (N'permits.divide.difference', N'kz', N'Бөліктер {entered} береді, есептелген сан {number} тең. Бөлуге қалғаны: {difference}.'),
    (N'permits.divide.rest', N'ru', N'Остаток записать на {permit}'),
    (N'permits.divide.rest', N'kz', N'Қалғанын {permit} рұқсатына жазу'),
    (N'permits.divide.removed', N'ru', N'Если все части пусты, разделение снимается: отчёт целиком учитывает число для {permit}.'),
    (N'permits.divide.removed', N'kz', N'Барлық бөліктер бос болса, бөлу алынады: есеп санды {permit} рұқсатына толығымен есептейді.'),
    (N'permits.divide.exact', N'ru', N'Введите часть каждого разрешения; вместе они должны точно давать вычисленное число. Если число будет пересчитано и изменится, его нужно разделить заново.'),
    (N'permits.divide.exact', N'kz', N'Әр рұқсаттың бөлігін енгізіңіз; олар бірге есептелген санды дәл беруі керек. Сан қайта есептеліп өзгерсе, оны қайта бөлу керек.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'validation.permit.partsOutOfDate', N'en', N'{month} ({column}): the calculated number was divided between permits, and then it changed: the parts give {entered}, the number is {calculated}. The report counts it whole to {permit}, in force at the end of the month. Open the cell and divide the number again.', 1),
    (N'validation.permit.splitDiffers', N'en', N'{month} ({column}): the month is shared by permits {permits}; the number is {number}, its parts give {entered}, the difference is {difference}. Open the cell and divide the number again, so that the parts give it exactly; Submit is blocked until then.', 1),
    (N'err.ECR-REQ-0422.permitPartsSum', N'en', N'Not saved: in {month} the parts give {entered}, the calculated number is {calculated}, so {difference} is left over. Change the parts so that together they give the calculated number.', 1),
    (N'err.ECR-REQ-0422.permitPartsIncomplete', N'en', N'Not saved: a calculated number is divided only as a whole, and {month} is shared by {count} permits. Enter the part of each permit, or empty all the parts to leave the number undivided.', 1),
    (N'err.ECR-REQ-0422.permitPartsSeveralResults', N'en', N'Not saved: in {month} this number adds up several results of a methodology, so its parts would belong to none of them. Empty all the parts to leave the number whole.', 1),
    (N'err.ECR-REQ-0422.permitPartsPlaceUnknown', N'en', N'Not saved: the number of {month} was calculated before the system kept the table of a result, and a report would not find its row. Recalculate the period, then divide the number again.', 1),
    (N'permits.history.placeUnknown', N'en', N'This number cannot be divided yet: it was calculated before the system kept the table of a result, and a report would not find its row. Recalculate the period, then divide the number between the permits.', 1),
    (N'permits.divide.open', N'en', N'Divide between permits', 1),
    (N'permits.divide.noRight', N'en', N'This number cannot be divided: you have no right to change this cell, or it is closed for changes. Ask the owner of the document.', 1),
    (N'permits.divide.change', N'en', N'Change the parts', 1),
    (N'permits.divide.again', N'en', N'Divide again', 1),
    (N'permits.divide.why', N'en', N'This number is calculated, and the permit changed in {month}. Until it is divided, the report counts it whole to {permit}, in force on {date}.', 1),
    (N'permits.divide.divided', N'en', N'{month}: the calculated number is divided between the permits as entered.', 1),
    (N'permits.divide.outOfDate', N'en', N'{month}: the number changed after it was divided. The parts give {entered}, the number is {number}. Until you divide it again, the report counts it whole to {permit}, in force on {date}.', 1),
    (N'permits.divide.number', N'en', N'Calculated number: {value}', 1),
    (N'permits.divide.difference', N'en', N'The parts give {entered}, the calculated number is {number}. Left to divide: {difference}.', 1),
    (N'permits.divide.rest', N'en', N'Put the rest into {permit}', 1),
    (N'permits.divide.removed', N'en', N'With all the parts empty the division is removed: the report counts the number whole to {permit}.', 1),
    (N'permits.divide.exact', N'en', N'Enter the part of each permit; together they must give the calculated number exactly. If the number is calculated again and changes, it has to be divided again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
