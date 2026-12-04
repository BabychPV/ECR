-- RDS:report-datasets-ui ── en: екран звітних наборів (перелік /admin/report-datasets); ru/kz — порцією нижче ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'nav.reportDatasets',                          N'en', N'Report datasets', 1),
    (N'nav.reportDatasets.description',              N'en', N'Stable views for external reports, built from template tables whose structure changes between versions.', 1),
    (N'reportDatasets.title',                        N'en', N'Report datasets', 1),
    (N'reportDatasets.subtitle',                     N'en', N'Each dataset is a view rpt.ds_<code> that a report reads. Its columns stay the same while template tables change.', 1),
    (N'reportDatasets.col.name',                     N'en', N'Dataset', 1),
    (N'reportDatasets.col.view',                     N'en', N'View', 1),
    (N'reportDatasets.col.templates',                N'en', N'Templates', 1),
    (N'reportDatasets.col.consumer',                 N'en', N'Read by', 1),
    (N'reportDatasets.col.revision',                 N'en', N'Revision', 1),
    (N'reportDatasets.col.state',                    N'en', N'State', 1),
    (N'reportDatasets.state.published',              N'en', N'Published', 1),
    (N'reportDatasets.state.publishedWithDraft',     N'en', N'Unpublished changes', 1),
    (N'reportDatasets.state.draftOnly',              N'en', N'Draft', 1),
    (N'reportDatasets.state.inactive',               N'en', N'Switched off', 1),
    (N'reportDatasets.search.label',                 N'en', N'Search datasets', 1),
    (N'reportDatasets.search.placeholder',           N'en', N'Code, name, report or template', 1),
    (N'reportDatasets.empty.title',                  N'en', N'No report datasets yet', 1),
    (N'reportDatasets.empty.hint',                   N'en', N'A dataset gives a report one stable view over template tables. Datasets are created from a description file for now.', 1),
    (N'reportDatasets.noMatches',                    N'en', N'No datasets match the search', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- RDS:report-datasets-ui ── кінець секції ──
-- RDS:report-datasets-ui ── ru/kz: ті самі ключі; en — порцією вище ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'nav.reportDatasets',                          N'ru', N'Отчётные наборы'),
    (N'nav.reportDatasets',                          N'kz', N'Есептік жиынтықтар'),
    (N'nav.reportDatasets.description',              N'ru', N'Стабильные представления для внешних отчётов, собранные из таблиц шаблона, структура которых меняется между версиями.'),
    (N'nav.reportDatasets.description',              N'kz', N'Құрылымы нұсқадан нұсқаға өзгеретін үлгі кестелерінен жиналған, сыртқы есептерге арналған тұрақты көріністер.'),
    (N'reportDatasets.title',                        N'ru', N'Отчётные наборы'),
    (N'reportDatasets.title',                        N'kz', N'Есептік жиынтықтар'),
    (N'reportDatasets.subtitle',                     N'ru', N'Каждый набор — представление rpt.ds_<код>, которое читает отчёт. Его колонки остаются теми же, пока таблицы шаблона меняются.'),
    (N'reportDatasets.subtitle',                     N'kz', N'Әр жиынтық — есеп оқитын rpt.ds_<код> көрінісі. Үлгі кестелері өзгерсе де, оның бағандары сол күйінде қалады.'),
    (N'reportDatasets.col.name',                     N'ru', N'Набор'),
    (N'reportDatasets.col.name',                     N'kz', N'Жиынтық'),
    (N'reportDatasets.col.view',                     N'ru', N'Представление'),
    (N'reportDatasets.col.view',                     N'kz', N'Көрініс'),
    (N'reportDatasets.col.templates',                N'ru', N'Шаблоны'),
    (N'reportDatasets.col.templates',                N'kz', N'Үлгілер'),
    (N'reportDatasets.col.consumer',                 N'ru', N'Кто читает'),
    (N'reportDatasets.col.consumer',                 N'kz', N'Кім оқиды'),
    (N'reportDatasets.col.revision',                 N'ru', N'Редакция'),
    (N'reportDatasets.col.revision',                 N'kz', N'Редакция'),
    (N'reportDatasets.col.state',                    N'ru', N'Состояние'),
    (N'reportDatasets.col.state',                    N'kz', N'Күйі'),
    (N'reportDatasets.state.published',              N'ru', N'Опубликован'),
    (N'reportDatasets.state.published',              N'kz', N'Жарияланған'),
    (N'reportDatasets.state.publishedWithDraft',     N'ru', N'Есть неопубликованные правки'),
    (N'reportDatasets.state.publishedWithDraft',     N'kz', N'Жарияланбаған түзетулер бар'),
    (N'reportDatasets.state.draftOnly',              N'ru', N'Черновик'),
    (N'reportDatasets.state.draftOnly',              N'kz', N'Жоба'),
    (N'reportDatasets.state.inactive',               N'ru', N'Отключён'),
    (N'reportDatasets.state.inactive',               N'kz', N'Өшірілген'),
    (N'reportDatasets.search.label',                 N'ru', N'Поиск наборов'),
    (N'reportDatasets.search.label',                 N'kz', N'Жиынтықтарды іздеу'),
    (N'reportDatasets.search.placeholder',           N'ru', N'Код, название, отчёт или шаблон'),
    (N'reportDatasets.search.placeholder',           N'kz', N'Код, атау, есеп немесе үлгі'),
    (N'reportDatasets.empty.title',                  N'ru', N'Отчётных наборов пока нет'),
    (N'reportDatasets.empty.title',                  N'kz', N'Есептік жиынтықтар әзірге жоқ'),
    (N'reportDatasets.empty.hint',                   N'ru', N'Набор даёт отчёту одно стабильное представление поверх таблиц шаблона. Пока наборы создаются из файла описания.'),
    (N'reportDatasets.empty.hint',                   N'kz', N'Жиынтық есепке үлгі кестелерінің үстінен бір тұрақты көрініс береді. Әзірге жиынтықтар сипаттама файлынан құрылады.'),
    (N'reportDatasets.noMatches',                    N'ru', N'По запросу наборов не найдено'),
    (N'reportDatasets.noMatches',                    N'kz', N'Іздеу бойынша жиынтықтар табылмады')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- RDS:report-datasets-ui ── кінець секції ──
