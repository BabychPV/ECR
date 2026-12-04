-- RDS:report-datasets ── en: звітні набори (вʼюхи rpt.ds_* з мапінгом таблиць шаблону); ru/kz — порцією нижче ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'permission.ReportDataset.View',        N'en', N'View report datasets', 1),
    (N'permission.ReportDataset.Edit',        N'en', N'Create report datasets and edit drafts', 1),
    (N'permission.ReportDataset.Publish',     N'en', N'Publish report dataset revisions (changes the view reports read)', 1),
    (N'permission.ReportDataset.PreviewData', N'en', N'Preview report dataset rows (shows data regardless of document access, audited)', 1),
    (N'err.ECR-RDS-0404',                 N'en', N'Report dataset not found', 1),
    (N'err.ECR-RDS-0404.dataset',         N'en', N'Report dataset {datasetId} does not exist.', 1),
    (N'err.ECR-RDS-0409',                 N'en', N'The report dataset has changed', 1),
    (N'err.ECR-RDS-0409.codeTaken',       N'en', N'A report dataset with code {code} already exists.', 1),
    (N'err.ECR-RDS-0409.draftChanged',    N'en', N'Another user has changed or published this draft. Reload it and repeat your changes.', 1),
    (N'err.ECR-RDS-0409.revisionFrozen',  N'en', N'A published revision cannot be changed. Edit the draft and publish a new revision.', 1),
    (N'err.ECR-RDS-0422',                 N'en', N'The report dataset description is not valid', 1),
    (N'err.ECR-RDS-0422.invalid',         N'en', N'The report dataset description did not pass the check. See the list of problems.', 1),
    (N'err.ECR-RDS-0422.projectRequired', N'en', N'Choose a project to preview the data.', 1),
    (N'err.ECR-RDS-0422.cannotBuild',     N'en', N'The view cannot be built from this description: {reason}', 1),
    (N'health.check.reportdatasets',      N'en', N'Report datasets (SSRS)', 1),
    (N'health.reportdatasets.ok',         N'en', N'Report dataset views (rpt.ds_*) match the published revisions.', 1),
    (N'health.reportdatasets.stale',      N'en', N'Some report datasets have a published revision without its view, so reports read the previous revision or nothing: {details}. Open the dataset, check its description and publish again, or run EXEC rpt.usp_GenerateDatasetViews.', 1),
    (N'health.reportdatasets.unknown',    N'en', N'The state of report dataset views could not be read. See the application log.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- RDS:report-datasets ── кінець секції ──
-- RDS:report-datasets ── ru/kz: ті самі ключі; en — порцією вище ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'permission.ReportDataset.View',        N'ru', N'Просмотр отчётных наборов'),
    (N'permission.ReportDataset.View',        N'kz', N'Есептік жиынтықтарды қарау'),
    (N'permission.ReportDataset.Edit',        N'ru', N'Создание отчётных наборов и правка черновиков'),
    (N'permission.ReportDataset.Edit',        N'kz', N'Есептік жиынтықтарды құру және жобаларын өңдеу'),
    (N'permission.ReportDataset.Publish',     N'ru', N'Публикация редакций отчётных наборов (меняет представление, которое читают отчёты)'),
    (N'permission.ReportDataset.Publish',     N'kz', N'Есептік жиынтық редакцияларын жариялау (есептер оқитын көріністі өзгертеді)'),
    (N'permission.ReportDataset.PreviewData', N'ru', N'Просмотр строк отчётного набора (показывает данные независимо от доступа к документам, с записью в журнал)'),
    (N'permission.ReportDataset.PreviewData', N'kz', N'Есептік жиынтық жолдарын қарау (құжаттарға қол жеткізуге қарамастан деректерді көрсетеді, журналға жазылады)'),
    (N'err.ECR-RDS-0404',                 N'ru', N'Отчётный набор не найден'),
    (N'err.ECR-RDS-0404',                 N'kz', N'Есептік жиынтық табылмады'),
    (N'err.ECR-RDS-0404.dataset',         N'ru', N'Отчётного набора {datasetId} не существует.'),
    (N'err.ECR-RDS-0404.dataset',         N'kz', N'{datasetId} есептік жиынтығы жоқ.'),
    (N'err.ECR-RDS-0409',                 N'ru', N'Отчётный набор изменился'),
    (N'err.ECR-RDS-0409',                 N'kz', N'Есептік жиынтық өзгерді'),
    (N'err.ECR-RDS-0409.codeTaken',       N'ru', N'Отчётный набор с кодом {code} уже существует.'),
    (N'err.ECR-RDS-0409.codeTaken',       N'kz', N'{code} коды бар есептік жиынтық бұрыннан бар.'),
    (N'err.ECR-RDS-0409.draftChanged',    N'ru', N'Этот черновик изменил или опубликовал другой пользователь. Перечитайте его и повторите правки.'),
    (N'err.ECR-RDS-0409.draftChanged',    N'kz', N'Бұл жобаны басқа пайдаланушы өзгертті немесе жариялады. Оны қайта оқып, түзетулерді қайталаңыз.'),
    (N'err.ECR-RDS-0409.revisionFrozen',  N'ru', N'Опубликованная редакция не изменяется. Правьте черновик и опубликуйте новую редакцию.'),
    (N'err.ECR-RDS-0409.revisionFrozen',  N'kz', N'Жарияланған редакция өзгермейді. Жобаны өңдеп, жаңа редакцияны жариялаңыз.'),
    (N'err.ECR-RDS-0422',                 N'ru', N'Описание отчётного набора некорректно'),
    (N'err.ECR-RDS-0422',                 N'kz', N'Есептік жиынтық сипаттамасы дұрыс емес'),
    (N'err.ECR-RDS-0422.invalid',         N'ru', N'Описание отчётного набора не прошло проверку. Смотрите список проблем.'),
    (N'err.ECR-RDS-0422.invalid',         N'kz', N'Есептік жиынтық сипаттамасы тексеруден өтпеді. Мәселелер тізімін қараңыз.'),
    (N'err.ECR-RDS-0422.projectRequired', N'ru', N'Выберите проект, чтобы просмотреть данные.'),
    (N'err.ECR-RDS-0422.projectRequired', N'kz', N'Деректерді қарау үшін жобаны таңдаңыз.'),
    (N'err.ECR-RDS-0422.cannotBuild',     N'ru', N'Представление не собирается из этого описания: {reason}'),
    (N'err.ECR-RDS-0422.cannotBuild',     N'kz', N'Бұл сипаттамадан көрініс құрастырылмайды: {reason}'),
    (N'health.check.reportdatasets',      N'ru', N'Отчётные наборы (SSRS)'),
    (N'health.check.reportdatasets',      N'kz', N'Есептік жиынтықтар (SSRS)'),
    (N'health.reportdatasets.ok',         N'ru', N'Представления отчётных наборов (rpt.ds_*) соответствуют опубликованным редакциям.'),
    (N'health.reportdatasets.ok',         N'kz', N'Есептік жиынтық көріністері (rpt.ds_*) жарияланған редакцияларға сәйкес келеді.'),
    (N'health.reportdatasets.stale',      N'ru', N'У некоторых отчётных наборов опубликованная редакция не имеет своего представления, отчёты читают предыдущую редакцию или ничего: {details}. Откройте набор, проверьте описание и опубликуйте снова либо выполните EXEC rpt.usp_GenerateDatasetViews.'),
    (N'health.reportdatasets.stale',      N'kz', N'Кейбір есептік жиынтықтардың жарияланған редакциясының өз көрінісі жоқ, есептер алдыңғы редакцияны оқиды немесе ештеңе оқымайды: {details}. Жиынтықты ашып, сипаттамасын тексеріп, қайта жариялаңыз немесе EXEC rpt.usp_GenerateDatasetViews орындаңыз.'),
    (N'health.reportdatasets.unknown',    N'ru', N'Состояние представлений отчётных наборов прочитать не удалось. См. журнал приложения.'),
    (N'health.reportdatasets.unknown',    N'kz', N'Есептік жиынтық көріністерінің күйін оқу мүмкін болмады. Қолданба журналын қараңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- RDS:report-datasets ── кінець секції ──
