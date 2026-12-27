-- HEALTH:recalc-outbox -- check `recalcoutbox` on /health/ready: recalculations that could not be queued (`RecalcOutboxHealthCheck`).
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'health.check.recalcoutbox',        N'en', N'Recalculations waiting for the queue', 1),
    (N'health.recalcoutbox.ok',           N'en', N'Every changed document was put in the recalculation queue.', 1),
    (N'health.recalcoutbox.waiting',      N'en', N'Recalculations that could not be put in the queue: {count}; the oldest has been waiting for {minutes} min. The changes are saved, but the numbers of these documents are old. After a methodology publish their sheets cannot be submitted or approved either. The system keeps trying by itself; remove the cause, and it will succeed. After a publish, "Recalculate whole document" in the document helps too.', 1),
    (N'health.recalcoutbox.cause',        N'en', N'Last error (recalculation intent {intent}, {key}): {error}', 1),
    (N'health.recalcoutbox.causeHidden',  N'en', N'An administrator sees the cause on this card.', 1),
    (N'health.recalcoutbox.which',        N'en', N'Waiting: {documents}. The next attempt is at {next}. Until then these periods cannot be submitted or approved. Remove the cause; the service log has the details under the number of the recalculation intent.', 1),
    (N'health.recalcoutbox.restart',      N'en', N'To try again at once, restart the ECR service after that.', 1),
    (N'health.recalcoutbox.notTaken',     N'en', N'Recalculations after a change have not been put in the queue for {minutes} min: the part of the service that does it is not running. The changes are saved, but the numbers of these documents are old. Restart the ECR service; the waiting recalculations then start by themselves.', 1),
    (N'health.recalcoutbox.unknown',      N'en', N'It is not known whether recalculations are waiting: the database did not answer. See the card "Database" and the service log.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'health.check.recalcoutbox',        N'ru', N'Пересчёты, ожидающие очереди'),
    (N'health.check.recalcoutbox',        N'kz', N'Кезекті күтіп тұрған қайта есептеулер'),
    (N'health.recalcoutbox.ok',           N'ru', N'Все изменённые документы поставлены в очередь на пересчёт.'),
    (N'health.recalcoutbox.ok',           N'kz', N'Барлық өзгертілген құжаттар қайта есептеу кезегіне қойылған.'),
    (N'health.recalcoutbox.waiting',      N'ru', N'Пересчёты, которые не удалось поставить в очередь: {count}; самый старый ждёт {minutes} мин. Изменения сохранены, но числа этих документов старые. После публикации методологии их листы также нельзя подать или утвердить. Система продолжает попытки сама: устраните причину, и пересчёт начнётся. После публикации помогает и действие «Пересчитать весь документ» в самом документе.'),
    (N'health.recalcoutbox.waiting',      N'kz', N'Кезекке қойылмаған қайта есептеулер: {count}; ең ескісі {minutes} минуттан бері күтіп тұр. Өзгерістер сақталған, бірақ бұл құжаттардың сандары ескі. Әдістеме жарияланғаннан кейін олардың парақтарын тапсыруға немесе бекітуге де болмайды. Жүйе әрекетті өзі қайталайды: себебін жойыңыз, сонда қайта есептеу басталады. Жариялаудан кейін құжаттағы «Бүкіл құжатты қайта есептеу» әрекеті де көмектеседі.'),
    (N'health.recalcoutbox.cause',        N'ru', N'Последняя ошибка (recalculation intent {intent}, {key}): {error}'),
    (N'health.recalcoutbox.cause',        N'kz', N'Соңғы қате (recalculation intent {intent}, {key}): {error}'),
    (N'health.recalcoutbox.causeHidden',  N'ru', N'Причину на этой карточке видит администратор.'),
    (N'health.recalcoutbox.causeHidden',  N'kz', N'Себебін бұл картадан әкімші көреді.'),
    (N'health.recalcoutbox.which',        N'ru', N'Ожидают: {documents}. Следующая попытка в {next}. До этого эти периоды нельзя подать или утвердить. Устраните причину; подробности - в журнале службы по номеру recalculation intent.'),
    (N'health.recalcoutbox.which',        N'kz', N'Күтіп тұр: {documents}. Келесі әрекет: {next}. Оған дейін бұл кезеңдерді тапсыруға немесе бекітуге болмайды. Себебін жойыңыз; толығырақ қызмет журналында recalculation intent нөмірі бойынша.'),
    (N'health.recalcoutbox.restart',      N'ru', N'Чтобы повторить сразу, после этого перезапустите службу ECR.'),
    (N'health.recalcoutbox.restart',      N'kz', N'Бірден қайталау үшін содан кейін ECR қызметін қайта іске қосыңыз.'),
    (N'health.recalcoutbox.notTaken',     N'ru', N'Пересчёты после изменений не ставятся в очередь уже {minutes} мин: часть службы, которая это делает, не работает. Изменения сохранены, но числа этих документов старые. Перезапустите службу ECR; ожидающие пересчёты после этого начнутся сами.'),
    (N'health.recalcoutbox.notTaken',     N'kz', N'Өзгерістерден кейінгі қайта есептеулер {minutes} минуттан бері кезекке қойылмай тұр: мұны орындайтын қызмет бөлігі жұмыс істемейді. Өзгерістер сақталған, бірақ бұл құжаттардың сандары ескі. ECR қызметін қайта іске қосыңыз; күтіп тұрған қайта есептеулер содан кейін өздігінен басталады.'),
    (N'health.recalcoutbox.unknown',      N'ru', N'Неизвестно, есть ли ожидающие пересчёты: база данных не ответила. Смотрите карточку «База данных» и журнал службы.'),
    (N'health.recalcoutbox.unknown',      N'kz', N'Күтіп тұрған қайта есептеулердің бар-жоғы белгісіз: дерекқор жауап бермеді. «Дерекқор» картасын және қызмет журналын қараңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
