-- CALCSUBJ:sync-progress ── all1217-pi-data-flow: прогрес синку потоку (дефект людини 17.12, FLERT_CONT_SG_PI: нескінченний спінер «Synchronisation is queued.», «NO DATA REACHES IT» під час першого синку) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.calcSubjectSync.starting', N'en', N'Starting: waiting for the source to answer…', 1),
    (N'jobs.calcSubjectSync.waiting', N'en', N'Waiting for source {source}: another synchronisation is reading it', 1),
    (N'jobs.calcSubjectSync.waitingAhead', N'en', N'Waiting for source {source} ({ahead} ahead)', 1),
    (N'jobs.calcSubjectSync.step', N'en', N'Month {step} of {steps} ({period}). Rows read so far: {rows}', 1),
    (N'extcalc.syncStarted', N'en', N'Synchronisation started. Progress is shown in the stream panel.', 1),
    (N'extcalc.syncProgress.title', N'en', N'Synchronisation in progress', 1),
    (N'extcalc.syncProgress.queued', N'en', N'Waiting in the job queue', 1),
    (N'extcalc.syncProgress.elapsed', N'en', N'Running for {time}', 1),
    (N'extcalc.syncProgress.cancel', N'en', N'Cancel synchronisation', 1),
    (N'extcalc.syncProgress.cancelAsked', N'en', N'Cancellation requested: the job stops at the next month boundary.', 1),
    (N'extcalc.syncResult.Succeeded', N'en', N'Synchronisation finished', 1),
    (N'extcalc.syncResult.Failed', N'en', N'Synchronisation failed', 1),
    (N'extcalc.syncResult.Cancelled', N'en', N'Synchronisation was cancelled', 1),
    (N'extcalc.syncResult.Unknown', N'en', N'Synchronisation status is unknown', 1),
    (N'extcalc.syncResult.unknownDetail', N'en', N'The job status can no longer be read (the job was removed or the service restarted). Check the stream state below; start the synchronisation again if the data has not arrived.', 1),
    (N'extcalc.syncCancelled', N'en', N'Synchronisation was cancelled.', 1),
    (N'extcalc.syncStatus.Cancelled', N'en', N'cancelled', 1),
    (N'pipeline.state.syncing', N'en', N'Synchronising…', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.calcSubjectSync.starting', N'ru', N'Начало: ждём ответа источника…'),
    (N'jobs.calcSubjectSync.starting', N'kz', N'Басталды: көздің жауабын күтеміз…'),
    (N'jobs.calcSubjectSync.waiting', N'ru', N'Ждёт источник {source}: его читает другая синхронизация'),
    (N'jobs.calcSubjectSync.waiting', N'kz', N'{source} көзін күтуде: оны басқа синхрондау оқып жатыр'),
    (N'jobs.calcSubjectSync.waitingAhead', N'ru', N'Ждёт источник {source} (впереди {ahead})'),
    (N'jobs.calcSubjectSync.waitingAhead', N'kz', N'{source} көзін күтуде (алда {ahead})'),
    (N'jobs.calcSubjectSync.step', N'ru', N'Месяц {step} из {steps} ({period}): прочитано строк — {rows}'),
    (N'jobs.calcSubjectSync.step', N'kz', N'{steps} айдың {step}-і ({period}): оқылған жол — {rows}'),
    (N'extcalc.syncStarted', N'ru', N'Синхронизация запущена. Ход — на панели потока.'),
    (N'extcalc.syncStarted', N'kz', N'Синхрондау басталды. Барысы — ағын панелінде.'),
    (N'extcalc.syncProgress.title', N'ru', N'Идёт синхронизация'),
    (N'extcalc.syncProgress.title', N'kz', N'Синхрондау жүріп жатыр'),
    (N'extcalc.syncProgress.queued', N'ru', N'Ждёт в очереди задач'),
    (N'extcalc.syncProgress.queued', N'kz', N'Тапсырмалар кезегінде күтуде'),
    (N'extcalc.syncProgress.elapsed', N'ru', N'Идёт {time}'),
    (N'extcalc.syncProgress.elapsed', N'kz', N'{time} бойы жүріп жатыр'),
    (N'extcalc.syncProgress.cancel', N'ru', N'Отменить синхронизацию'),
    (N'extcalc.syncProgress.cancel', N'kz', N'Синхрондауды болдырмау'),
    (N'extcalc.syncProgress.cancelAsked', N'ru', N'Отмена запрошена: задача остановится на границе следующего месяца.'),
    (N'extcalc.syncProgress.cancelAsked', N'kz', N'Болдырмау сұралды: тапсырма келесі ай шегінде тоқтайды.'),
    (N'extcalc.syncResult.Succeeded', N'ru', N'Синхронизация завершена'),
    (N'extcalc.syncResult.Succeeded', N'kz', N'Синхрондау аяқталды'),
    (N'extcalc.syncResult.Failed', N'ru', N'Синхронизация не удалась'),
    (N'extcalc.syncResult.Failed', N'kz', N'Синхрондау сәтсіз аяқталды'),
    (N'extcalc.syncResult.Cancelled', N'ru', N'Синхронизация отменена'),
    (N'extcalc.syncResult.Cancelled', N'kz', N'Синхрондау болдырылмады'),
    (N'extcalc.syncResult.Unknown', N'ru', N'Состояние синхронизации неизвестно'),
    (N'extcalc.syncResult.Unknown', N'kz', N'Синхрондау күйі белгісіз'),
    (N'extcalc.syncResult.unknownDetail', N'ru', N'Состояние задачи больше не читается (задача удалена или служба перезапущена). Проверьте состояние потока ниже; если данные не пришли — запустите синхронизацию снова.'),
    (N'extcalc.syncResult.unknownDetail', N'kz', N'Тапсырма күйі енді оқылмайды (тапсырма жойылды немесе қызмет қайта іске қосылды). Төмендегі ағын күйін тексеріңіз; деректер келмесе — синхрондауды қайта іске қосыңыз.'),
    (N'extcalc.syncCancelled', N'ru', N'Синхронизация отменена.'),
    (N'extcalc.syncCancelled', N'kz', N'Синхрондау болдырылмады.'),
    (N'extcalc.syncStatus.Cancelled', N'ru', N'отменена'),
    (N'extcalc.syncStatus.Cancelled', N'kz', N'болдырылмады'),
    (N'pipeline.state.syncing', N'ru', N'Синхронизируется…'),
    (N'pipeline.state.syncing', N'kz', N'Синхрондалуда…')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
