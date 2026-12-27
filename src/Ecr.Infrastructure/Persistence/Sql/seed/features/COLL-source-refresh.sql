-- COLL:source-refresh ── fx-source-refresh-button-and-hold: a person asks for the newest values of the sources; approval waits for them. ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.kind.sourceRefresh', N'en', N'Newest values of the source', 1),
    (N'jobs.sourceRefreshReading', N'en', N'Reading: {sources}', 1),
    (N'jobs.sourceRefreshOtherJobReads', N'en', N'Waiting: another job is reading the values for the time windows of the rows from {sources}. When it ends, this refresh goes on by itself.', 1),
    (N'jobs.sourceRefreshWriting', N'en', N'Writing the values into the document', 1),
    (N'jobs.sourceRefreshDone', N'en', N'The newest values are in the document', 1),
    (N'jobs.sourceRefreshFailed', N'en', N'The newest values did not come from: {sources}', 1),
    (N'err.ECR-INT-0503.sourceRefresh', N'en', N'The newest values did not come from: {sources}. The document keeps the earlier ones. Try again later or ask the administrator.', 1),
    (N'err.ECR-SUB-4221.sourceRefreshPending', N'en', N'The newest values of the source are on their way to this document. Wait until they are in the sheet and calculated, then try again.', 1),
    (N'err.ECR-ACCS-0403.sourceRefreshNotParticipant', N'en', N'Only those who fill in this sheet or approve it can ask for the newest values. Ask one of them.', 1),
    (N'err.ECR-DOC-0409.sourceRefreshApproved', N'en', N'This period is approved and does not change. To get new values, reopen the sheet for edits first.', 1),
    (N'err.ECR-DOC-0409.sourceRefreshPeriodNotOpen', N'en', N'This period is not open, so no values can be written into it. Ask the administrator to open the period.', 1),
    (N'err.ECR-DOC-0422.sourceRefreshNoSources', N'en', N'No source is connected to this document, so there is nothing to read.', 1),
    (N'workflow.sourceRefresh.action', N'en', N'Get the newest values of the source', 1),
    (N'workflow.sourceRefresh.lastValues', N'en', N'Last values came on {date}. {month} is read again; the state of the sheet does not change.', 1),
    (N'workflow.sourceRefresh.noLastValues', N'en', N'{month} is read again; the state of the sheet does not change.', 1),
    (N'workflow.sourceRefresh.waiting', N'en', N'Newest values of the source: waiting for their turn', 1),
    (N'workflow.sourceRefresh.reading', N'en', N'Newest values of the source: reading', 1),
    (N'workflow.sourceRefresh.writing', N'en', N'Newest values of the source: writing into the sheet', 1),
    (N'workflow.sourceRefresh.holds', N'en', N'Submitting and approving wait until they are in the sheet and calculated.', 1),
    (N'workflow.sourceRefresh.failed', N'en', N'The newest values did not come from: {sources}. The sheet keeps the earlier ones.', 1),
    (N'workflow.sourceRefresh.failedUnknown', N'en', N'The newest values did not come. The sheet keeps the earlier ones.', 1),
    (N'workflow.sourceRefresh.again', N'en', N'Try again', 1),
    (N'workflow.sourceRefreshed.refreshRequested', N'en', N'Asked for the newest values of the source', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- ⚠ kz: a working translation, to be checked by a terminologist.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.kind.sourceRefresh', N'ru', N'Новейшие значения источника'),
    (N'jobs.kind.sourceRefresh', N'kz', N'Дереккөздің ең жаңа мәндері'),
    (N'jobs.sourceRefreshReading', N'ru', N'Чтение: {sources}'),
    (N'jobs.sourceRefreshReading', N'kz', N'Оқылуда: {sources}'),
    (N'jobs.sourceRefreshOtherJobReads', N'ru', N'Ожидание: другая задача читает из {sources} значения за временные окна строк. Когда она закончит, это обновление продолжится само.'),
    (N'jobs.sourceRefreshOtherJobReads', N'kz', N'Күтуде: басқа тапсырма жолдардың уақыт терезелеріндегі мәндерді {sources} дереккөзінен оқып жатыр. Ол аяқталған соң бұл жаңарту өзі жалғасады.'),
    (N'jobs.sourceRefreshWriting', N'ru', N'Запись значений в документ'),
    (N'jobs.sourceRefreshWriting', N'kz', N'Мәндер құжатқа жазылуда'),
    (N'jobs.sourceRefreshDone', N'ru', N'Новейшие значения в документе'),
    (N'jobs.sourceRefreshDone', N'kz', N'Ең жаңа мәндер құжатта'),
    (N'jobs.sourceRefreshFailed', N'ru', N'Новейшие значения не пришли от: {sources}'),
    (N'jobs.sourceRefreshFailed', N'kz', N'Ең жаңа мәндер келмеді: {sources}'),
    (N'err.ECR-INT-0503.sourceRefresh', N'ru', N'Новейшие значения не пришли от: {sources}. В документе остались прежние. Повторите позже или обратитесь к администратору.'),
    (N'err.ECR-INT-0503.sourceRefresh', N'kz', N'Ең жаңа мәндер келмеді: {sources}. Құжатта бұрынғылары қалды. Кейінірек қайталаңыз немесе әкімшіге хабарласыңыз.'),
    (N'err.ECR-SUB-4221.sourceRefreshPending', N'ru', N'Новейшие значения источника ещё идут в этот документ. Дождитесь, пока они появятся в листе и будут рассчитаны, и повторите.'),
    (N'err.ECR-SUB-4221.sourceRefreshPending', N'kz', N'Дереккөздің ең жаңа мәндері осы құжатқа келе жатыр. Олар параққа түсіп, есептелгенше күтіп, қайталаңыз.'),
    (N'err.ECR-ACCS-0403.sourceRefreshNotParticipant', N'ru', N'Запросить новейшие значения могут только те, кто заполняет или утверждает этот лист. Обратитесь к ним.'),
    (N'err.ECR-ACCS-0403.sourceRefreshNotParticipant', N'kz', N'Ең жаңа мәндерді осы парақты толтыратын немесе бекітетін адамдар ғана сұрай алады. Соларға хабарласыңыз.'),
    (N'err.ECR-DOC-0409.sourceRefreshApproved', N'ru', N'Этот период утверждён и не меняется. Чтобы получить новые значения, сначала верните лист на доработку.'),
    (N'err.ECR-DOC-0409.sourceRefreshApproved', N'kz', N'Бұл кезең бекітілген, өзгермейді. Жаңа мәндер алу үшін алдымен парақты өңдеуге қайтарыңыз.'),
    (N'err.ECR-DOC-0409.sourceRefreshPeriodNotOpen', N'ru', N'Этот период не открыт, записать в него значения нельзя. Попросите администратора открыть период.'),
    (N'err.ECR-DOC-0409.sourceRefreshPeriodNotOpen', N'kz', N'Бұл кезең ашық емес, оған мән жазуға болмайды. Әкімшіден кезеңді ашуды сұраңыз.'),
    (N'err.ECR-DOC-0422.sourceRefreshNoSources', N'ru', N'К этому документу не подключён источник, читать нечего.'),
    (N'err.ECR-DOC-0422.sourceRefreshNoSources', N'kz', N'Бұл құжатқа дереккөз қосылмаған, оқитын ештеңе жоқ.'),
    (N'workflow.sourceRefresh.action', N'ru', N'Получить новейшие значения источника'),
    (N'workflow.sourceRefresh.action', N'kz', N'Дереккөздің ең жаңа мәндерін алу'),
    (N'workflow.sourceRefresh.lastValues', N'ru', N'Последние значения пришли {date}. {month} читается заново; состояние листа не меняется.'),
    (N'workflow.sourceRefresh.lastValues', N'kz', N'Соңғы мәндер {date} келді. {month} қайта оқылады; парақтың күйі өзгермейді.'),
    (N'workflow.sourceRefresh.noLastValues', N'ru', N'{month} читается заново; состояние листа не меняется.'),
    (N'workflow.sourceRefresh.noLastValues', N'kz', N'{month} қайта оқылады; парақтың күйі өзгермейді.'),
    (N'workflow.sourceRefresh.waiting', N'ru', N'Новейшие значения источника: ждут очереди'),
    (N'workflow.sourceRefresh.waiting', N'kz', N'Дереккөздің ең жаңа мәндері: кезек күтуде'),
    (N'workflow.sourceRefresh.reading', N'ru', N'Новейшие значения источника: чтение'),
    (N'workflow.sourceRefresh.reading', N'kz', N'Дереккөздің ең жаңа мәндері: оқылуда'),
    (N'workflow.sourceRefresh.writing', N'ru', N'Новейшие значения источника: запись в лист'),
    (N'workflow.sourceRefresh.writing', N'kz', N'Дереккөздің ең жаңа мәндері: параққа жазылуда'),
    (N'workflow.sourceRefresh.holds', N'ru', N'Подача и утверждение ждут, пока они будут в листе и рассчитаны.'),
    (N'workflow.sourceRefresh.holds', N'kz', N'Олар параққа түсіп, есептелгенше беру мен бекіту күтеді.'),
    (N'workflow.sourceRefresh.failed', N'ru', N'Новейшие значения не пришли от: {sources}. В листе остались прежние.'),
    (N'workflow.sourceRefresh.failed', N'kz', N'Ең жаңа мәндер келмеді: {sources}. Парақта бұрынғылары қалды.'),
    (N'workflow.sourceRefresh.failedUnknown', N'ru', N'Новейшие значения не пришли. В листе остались прежние.'),
    (N'workflow.sourceRefresh.failedUnknown', N'kz', N'Ең жаңа мәндер келмеді. Парақта бұрынғылары қалды.'),
    (N'workflow.sourceRefresh.again', N'ru', N'Повторить'),
    (N'workflow.sourceRefresh.again', N'kz', N'Қайталау'),
    (N'workflow.sourceRefreshed.refreshRequested', N'ru', N'Запрошены новейшие значения источника'),
    (N'workflow.sourceRefreshed.refreshRequested', N'kz', N'Дереккөздің ең жаңа мәндері сұралды')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
