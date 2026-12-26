-- JOBS:visible-messages ── ru/kz: причини задач і запис журналу, що писались готовим українським реченням; власна порція ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.abandoned', N'ru', N'Задача брошена: процесс, который её выполнял или держал в очереди, остановился — сигнал живости перестал поступать.'),
    (N'jobs.abandoned', N'kz', N'Тапсырма тасталды: оны орындаған немесе кезекте ұстаған процесс тоқтады — тірілік белгісі келуін тоқтатты.'),
    (N'jobs.workerRestarted', N'ru', N'Исполнитель перезапущен: задача не завершилась до остановки процесса.'),
    (N'jobs.workerRestarted', N'kz', N'Орындаушы қайта іске қосылды: тапсырма процесс тоқтағанға дейін аяқталмады.'),
    (N'jobs.applicationRestarted', N'ru', N'Приложение было перезапущено до завершения этой задачи. Пересчёт и обновление представлений отчётов начнутся снова сами, в новой задаче. Любую другую задачу запустите ещё раз, если её результат всё ещё нужен.'),
    (N'jobs.applicationRestarted', N'kz', N'Қолданба осы тапсырма аяқталғанға дейін қайта іске қосылды. Қайта есептеу және есеп көріністерін жаңарту жаңа тапсырмада өзі қайта басталады. Басқа тапсырманың нәтижесі әлі керек болса, оны қайта іске қосыңыз.'),
    (N'jobs.notResolvable', N'ru', N'Задача «{jobCode}» не создаётся из контейнера служб.'),
    (N'jobs.notResolvable', N'kz', N'«{jobCode}» тапсырмасы қызметтер контейнерінен жасалмайды.'),
    (N'jobs.notRegistered', N'ru', N'Задача «{jobCode}» не зарегистрирована.'),
    (N'jobs.notRegistered', N'kz', N'«{jobCode}» тапсырмасы тіркелмеген.'),
    (N'integrationAudit.sourceEventReconcileRemoved', N'ru', N'Полная сверка событий: события «{event}» (карта {map}) нет в источнике; строка «{row}» периода {period} удалена вместе со связью. Прогон {run}.'),
    (N'integrationAudit.sourceEventReconcileRemoved', N'kz', N'Оқиғаларды толық салыстыру: «{event}» оқиғасы (карта {map}) көзде жоқ; {period} кезеңінің «{row}» жолы байланысымен бірге жойылды. Іске қосу {run}.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- JOBS:visible-messages ── кінець секції ──
-- JOBS:visible-messages ── en: ті самі тексти; конверт ключа пишеться в itg.JobProgress.Error і aud.StructureChange.ChangeReason, мовою читача він стає при читанні ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.abandoned', N'en', N'The job was abandoned: the process that ran it or held it in the queue stopped, and its heartbeat ceased.', 1),
    (N'jobs.workerRestarted', N'en', N'The worker was restarted: the job did not finish before the process stopped.', 1),
    (N'jobs.applicationRestarted', N'en', N'The application was restarted before this job ended. A recalculation and an update of the report views start again by themselves, in a new job. Start any other job again if you still need its result.', 1),
    (N'jobs.notResolvable', N'en', N'The job "{jobCode}" cannot be created from the service container.', 1),
    (N'jobs.notRegistered', N'en', N'The job "{jobCode}" is not registered.', 1),
    (N'integrationAudit.sourceEventReconcileRemoved', N'en', N'Full event reconciliation: event "{event}" (map {map}) is no longer in the source; row "{row}" of period {period} was removed together with its link. Run {run}.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- JOBS:visible-messages ── кінець секції ──
