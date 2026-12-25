-- JOBS:messages-in-words -- the list of jobs speaks to a person: no ids, no month keys, no sentences of the code.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.calcSubjectComposition.done', N'en', N'Months queued for calculation: {queued}, could not be queued: {failed}. Not queued: approved months whose composition has changed: {approved}, months with a closed project window: {windowClosed}, months whose last calculation failed: {failedBefore}. Months checked for the first time: {remembered}.', 1),
    (N'jobs.calcSubjectRun.done', N'en', N'Calculation No. {run}. Source rows: {rows}, results: {results}. Rows without a published version for their date: {noVersion}, with errors: {withErrors}, left out by the script: {rejected}.', 1),
    (N'jobs.calcSubjectRun.doneDetails', N'en', N'Calculation No. {run}. Source rows: {rows}, results: {results}. Rows without a published version for their date: {noVersion}, with errors: {withErrors}, left out by the script: {rejected}. Details: {details}', 1),
    (N'jobs.calcSubjectRun.notStarted', N'en', N'No calculation was started.', 1),
    (N'jobs.calcSubjectRun.notWritten', N'en', N'The results of calculation No. {run} were not saved.', 1),
    (N'jobs.calcSubjectRun.skippedArchived', N'en', N'{period} was not calculated: the project {project} is in the archive. {message} Its numbers stay as they are.', 1),
    (N'jobs.calcSubjectRun.skippedNoProject', N'en', N'{period} was not calculated: no linked project contains this month. {message} To calculate it, link a project whose window includes this month.', 1),
    (N'jobs.calcSubjectRun.skippedWindowClosed', N'en', N'{period} was not calculated: the window of the project {project} is closed. {message} To calculate this month, extend the project window.', 1),
    (N'jobs.calcSubjectSync.done', N'en', N'Rows read: {read}, saved: {written}, deleted: {deleted}. Deletions not carried out by the safeguard: {kept}, values without a separator left out: {dropped}, changes in approved months: {approved}, rows without an id or a time: {withoutId}. No month has to be calculated again.', 1),
    (N'jobs.calcSubjectSync.doneQueued', N'en', N'Rows read: {read}, saved: {written}, deleted: {deleted}. Deletions not carried out by the safeguard: {kept}, values without a separator left out: {dropped}, changes in approved months: {approved}, rows without an id or a time: {withoutId}. Queued for calculation: {periods}.', 1),
    (N'jobs.reportViews.all', N'en', N'Checking the report views of all templates; only changed ones are built again.', 1),
    (N'jobs.reportViews.datasets', N'en', N'Building the datasets of the reports.', 1),
    (N'jobs.reportViews.stable', N'en', N'Building the report views that are common to all versions of the template.', 1),
    (N'jobs.reportViews.version', N'en', N'Building the report views: template version {step} of {steps}.', 1),
    (N'jobs.sourcePurge.busy', N'en', N'The data of a deleted source is still being read or calculated, so it is not erased yet. The next pass tries again by itself.', 1),
    (N'jobs.sourcePurge.done', N'en', N'Data of deleted sources is erased. Sources: {sources}, rows: {rows}.', 1),
    (N'jobs.sourcePurge.step', N'en', N'Erasing the data of a deleted source. Rows erased so far: {rows}.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.calcSubjectComposition.done', N'ru', N'Месяцев поставлено на расчёт: {queued}, не удалось поставить: {failed}. Не поставлены: утверждённые месяцы с изменившимся составом: {approved}, месяцы с закрытым окном проекта: {windowClosed}, месяцы, последний расчёт которых не удался: {failedBefore}. Месяцев проверено впервые: {remembered}.'),
    (N'jobs.calcSubjectComposition.done', N'kz', N'Есептеуге қойылған айлар: {queued}, қойылмай қалғаны: {failed}. Қойылмады: құрамы өзгерген бекітілген айлар: {approved}, жоба терезесі жабық айлар: {windowClosed}, соңғы есептеуі сәтсіз аяқталған айлар: {failedBefore}. Алғаш тексерілген айлар: {remembered}.'),
    (N'jobs.calcSubjectRun.done', N'ru', N'Расчёт № {run}. Строк источника: {rows}, результатов: {results}. Строк без опубликованной версии на их дату: {noVersion}, с ошибками: {withErrors}, отклонено скриптом: {rejected}.'),
    (N'jobs.calcSubjectRun.done', N'kz', N'№ {run} есептеу. Дереккөз жолдары: {rows}, нәтижелер: {results}. Күніне жарияланған нұсқасы жоқ жолдар: {noVersion}, қателері бар: {withErrors}, скрипт қабылдамағаны: {rejected}.'),
    (N'jobs.calcSubjectRun.doneDetails', N'ru', N'Расчёт № {run}. Строк источника: {rows}, результатов: {results}. Строк без опубликованной версии на их дату: {noVersion}, с ошибками: {withErrors}, отклонено скриптом: {rejected}. Подробности: {details}'),
    (N'jobs.calcSubjectRun.doneDetails', N'kz', N'№ {run} есептеу. Дереккөз жолдары: {rows}, нәтижелер: {results}. Күніне жарияланған нұсқасы жоқ жолдар: {noVersion}, қателері бар: {withErrors}, скрипт қабылдамағаны: {rejected}. Толығырақ: {details}'),
    (N'jobs.calcSubjectRun.notStarted', N'ru', N'Расчёт не запускался.'),
    (N'jobs.calcSubjectRun.notStarted', N'kz', N'Есептеу іске қосылмады.'),
    (N'jobs.calcSubjectRun.notWritten', N'ru', N'Результаты расчёта № {run} не сохранены.'),
    (N'jobs.calcSubjectRun.notWritten', N'kz', N'№ {run} есептеу нәтижелері сақталмады.'),
    (N'jobs.calcSubjectRun.skippedArchived', N'ru', N'{period}: расчёт не выполнен, проект {project} в архиве. {message} Его числа остаются прежними.'),
    (N'jobs.calcSubjectRun.skippedArchived', N'kz', N'{period}: есептеу орындалмады, {project} жобасы мұрағатта. {message} Оның сандары өзгеріссіз қалады.'),
    (N'jobs.calcSubjectRun.skippedNoProject', N'ru', N'{period}: расчёт не выполнен, этого месяца нет ни в одном связанном проекте. {message} Чтобы рассчитать его, свяжите проект, в окно которого входит этот месяц.'),
    (N'jobs.calcSubjectRun.skippedNoProject', N'kz', N'{period}: есептеу орындалмады, бұл ай байланысты жобалардың ешқайсысында жоқ. {message} Оны есептеу үшін терезесіне осы ай кіретін жобаны байланыстырыңыз.'),
    (N'jobs.calcSubjectRun.skippedWindowClosed', N'ru', N'{period}: расчёт не выполнен, окно проекта {project} закрыто. {message} Чтобы рассчитать этот месяц, продлите окно проекта.'),
    (N'jobs.calcSubjectRun.skippedWindowClosed', N'kz', N'{period}: есептеу орындалмады, {project} жобасының терезесі жабық. {message} Осы айды есептеу үшін жоба терезесін ұзартыңыз.'),
    (N'jobs.calcSubjectSync.done', N'ru', N'Строк прочитано: {read}, сохранено: {written}, удалено: {deleted}. Удалений не выполнено из-за предохранителя: {kept}, пропущено значений без разделителя: {dropped}, изменений в утверждённых месяцах: {approved}, строк без идентификатора или времени: {withoutId}. Пересчитывать месяцы не нужно.'),
    (N'jobs.calcSubjectSync.done', N'kz', N'Оқылған жолдар: {read}, сақталғаны: {written}, жойылғаны: {deleted}. Сақтандырғышқа байланысты орындалмаған жою: {kept}, бөлгіші жоқ өткізілген мәндер: {dropped}, бекітілген айлардағы өзгерістер: {approved}, идентификаторы немесе уақыты жоқ жолдар: {withoutId}. Айларды қайта есептеу қажет емес.'),
    (N'jobs.calcSubjectSync.doneQueued', N'ru', N'Строк прочитано: {read}, сохранено: {written}, удалено: {deleted}. Удалений не выполнено из-за предохранителя: {kept}, пропущено значений без разделителя: {dropped}, изменений в утверждённых месяцах: {approved}, строк без идентификатора или времени: {withoutId}. Поставлены на расчёт: {periods}.'),
    (N'jobs.calcSubjectSync.doneQueued', N'kz', N'Оқылған жолдар: {read}, сақталғаны: {written}, жойылғаны: {deleted}. Сақтандырғышқа байланысты орындалмаған жою: {kept}, бөлгіші жоқ өткізілген мәндер: {dropped}, бекітілген айлардағы өзгерістер: {approved}, идентификаторы немесе уақыты жоқ жолдар: {withoutId}. Есептеуге қойылды: {periods}.'),
    (N'jobs.reportViews.all', N'ru', N'Проверяются представления отчётов всех шаблонов; заново строятся только изменившиеся.'),
    (N'jobs.reportViews.all', N'kz', N'Барлық үлгілердің есеп көріністері тексерілуде; тек өзгергендері қайта құрылады.'),
    (N'jobs.reportViews.datasets', N'ru', N'Строятся наборы данных отчётов.'),
    (N'jobs.reportViews.datasets', N'kz', N'Есептердің деректер жиындары құрылуда.'),
    (N'jobs.reportViews.stable', N'ru', N'Строятся представления отчётов, общие для всех версий шаблона.'),
    (N'jobs.reportViews.stable', N'kz', N'Үлгінің барлық нұсқаларына ортақ есеп көріністері құрылуда.'),
    (N'jobs.reportViews.version', N'ru', N'Строятся представления отчётов: версия шаблона {step} из {steps}.'),
    (N'jobs.reportViews.version', N'kz', N'Есеп көріністері құрылуда: үлгі нұсқасы {step}, барлығы {steps}.'),
    (N'jobs.sourcePurge.busy', N'ru', N'Данные удалённого источника ещё читаются или рассчитываются, поэтому пока не стёрты. Следующий проход повторит попытку сам.'),
    (N'jobs.sourcePurge.busy', N'kz', N'Жойылған дереккөздің деректері әлі оқылуда немесе есептелуде, сондықтан әзірге өшірілмеді. Келесі өту әрекетті өзі қайталайды.'),
    (N'jobs.sourcePurge.done', N'ru', N'Данные удалённых источников стёрты. Источников: {sources}, строк: {rows}.'),
    (N'jobs.sourcePurge.done', N'kz', N'Жойылған дереккөздердің деректері өшірілді. Дереккөздер: {sources}, жолдар: {rows}.'),
    (N'jobs.sourcePurge.step', N'ru', N'Стираются данные удалённого источника. Строк стёрто: {rows}.'),
    (N'jobs.sourcePurge.step', N'kz', N'Жойылған дереккөздің деректері өшірілуде. Өшірілген жолдар: {rows}.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO

INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'jobs.absorbedBy', N'en', N'Superseded by job {jobId}, queued for the same target.', N'Replaced by a newer job for the same target, so this one was not carried out. Nothing has to be done.'),
    (N'jobs.absorbedBy', N'ru', N'Заменена задачей {jobId}, поставленной в очередь для той же цели.', N'Заменена более новой задачей для той же цели, поэтому не выполнялась. Ничего делать не нужно.'),
    (N'jobs.absorbedBy', N'kz', N'Сол мақсатқа кезекке қойылған {jobId} тапсырмасымен ауыстырылды.', N'Сол мақсатқа арналған жаңарақ тапсырмамен ауыстырылды, сондықтан орындалған жоқ. Ештеңе істеу қажет емес.'),
    (N'jobs.coveredByApprovedRecalculation', N'en', N'Not needed: covered by the recalculation including approved sheets (job {jobId}).', N'Not needed: this work is done by the recalculation that includes approved sheets.'),
    (N'jobs.coveredByApprovedRecalculation', N'ru', N'Не требуется: эту работу выполнит пересчёт вместе с утверждёнными листами (задача {jobId}).', N'Не требуется: эту работу выполнит пересчёт вместе с утверждёнными листами.'),
    (N'jobs.coveredByApprovedRecalculation', N'kz', N'Қажет емес: бұл жұмысты бекітілген парақтармен бірге қайта есептеу орындайды ({jobId} тапсырмасы).', N'Қажет емес: бұл жұмысты бекітілген парақтармен бірге қайта есептеу орындайды.'),
    (N'jobs.coveredByRecalculation', N'en', N'Covered: recalculation job {jobId} recalculates this document for period {period}; this job completes together with it.', N'Another recalculation of this document for {period} is already running; this job finishes together with it.'),
    (N'jobs.coveredByRecalculation', N'ru', N'Покрыто: задача пересчёта {jobId} пересчитывает этот документ за период {period}; эта задача завершится вместе с ней.', N'Этот документ уже пересчитывается другой задачей ({period}); эта задача завершится вместе с ней.'),
    (N'jobs.coveredByRecalculation', N'kz', N'Қамтылған: {jobId} қайта есептеу тапсырмасы осы құжатты {period} кезеңі үшін қайта есептейді; бұл тапсырма онымен бірге аяқталады.', N'Бұл құжатты басқа тапсырма қайта есептеп жатыр ({period}); бұл тапсырма онымен бірге аяқталады.'),
    (N'jobs.calcSubjectSync.step', N'en', N'Month {step} of {steps} ({period}): {rows} rows read so far', N'Month {step} of {steps} ({period}). Rows read so far: {rows}')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
