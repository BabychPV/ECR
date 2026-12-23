-- HEALTH:recalc-outbox -- check `recalcoutbox` on /health/ready: recalculations that could not be queued for a long time
-- (`RecalcOutboxHealthCheck`).
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'health.check.recalcoutbox',   N'en', N'Recalculations waiting for the queue', 1),
    (N'health.recalcoutbox.ok',      N'en', N'Every changed document was put in the recalculation queue.', 1),
    (N'health.recalcoutbox.waiting', N'en', N'Recalculations that could not be put in the queue: {count}; the oldest has been waiting for {minutes} min. The changes are saved, but the numbers of these documents may be old. The system keeps trying by itself. Find "Recalculation intent" in the service log for the cause and remove it; nothing has to be started by hand.', 1),
    (N'health.recalcoutbox.unknown', N'en', N'It is not known whether recalculations are waiting: the database did not answer. See the card "Database" and the service log.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'health.check.recalcoutbox',   N'ru', N'Пересчёты, ожидающие очереди'),
    (N'health.check.recalcoutbox',   N'kz', N'Кезекті күтіп тұрған қайта есептеулер'),
    (N'health.recalcoutbox.ok',      N'ru', N'Все изменённые документы поставлены в очередь на пересчёт.'),
    (N'health.recalcoutbox.ok',      N'kz', N'Барлық өзгертілген құжаттар қайта есептеу кезегіне қойылған.'),
    (N'health.recalcoutbox.waiting', N'ru', N'Пересчёты, которые не удалось поставить в очередь: {count}; самый старый ждёт {minutes} мин. Изменения сохранены, но числа этих документов могут быть старыми. Система продолжает попытки сама. Причину ищите в журнале службы по словам "Recalculation intent" и устраните её; вручную запускать ничего не нужно.'),
    (N'health.recalcoutbox.waiting', N'kz', N'Кезекке қойылмаған қайта есептеулер: {count}; ең ескісі {minutes} минуттан бері күтіп тұр. Өзгерістер сақталған, бірақ бұл құжаттардың сандары ескі болуы мүмкін. Жүйе әрекетті өзі қайталайды. Себебін қызмет журналынан "Recalculation intent" сөздері бойынша тауып, жойыңыз; қолмен ештеңе іске қосудың қажеті жоқ.'),
    (N'health.recalcoutbox.unknown', N'ru', N'Неизвестно, есть ли ожидающие пересчёты: база данных не ответила. Смотрите карточку «База данных» и журнал службы.'),
    (N'health.recalcoutbox.unknown', N'kz', N'Күтіп тұрған қайта есептеулердің бар-жоғы белгісіз: дерекқор жауап бермеді. «Дерекқор» картасын және қызмет журналын қараңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
