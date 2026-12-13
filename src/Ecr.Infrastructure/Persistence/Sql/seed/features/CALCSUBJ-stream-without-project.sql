-- CALCSUBJ:stream-without-project ── ru/kz: рядки потоку без проєкту під вікном проєкту (project-window, етап 4d, §7.5); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-CALC-0409.calcSubjectPeriodWithoutProject', N'ru', N'Месяц {periodKey} расчёта {code} не относится ни к одному активному проекту: строки сохранены, но не рассчитываются и не согласуются. Привяжите поток к проекту этого периода или активируйте проект-черновик.'),
    (N'err.ECR-CALC-0409.calcSubjectPeriodWithoutProject', N'kz', N'{code} есебінің {periodKey} айы ешбір белсенді жобаға жатпайды: жолдар сақталған, бірақ есептелмейді және келісілмейді. Ағынды осы кезеңнің жобасына байланыстырыңыз немесе нобай күйіндегі жобаны белсендіріңіз.'),
    (N'extcalc.recv.withoutProject', N'ru', N'Строк без проекта (не рассчитываются, нет в отчётах)'),
    (N'extcalc.recv.withoutProject', N'kz', N'Жобасыз жолдар (есептелмейді, есептерде жоқ)'),
    (N'extcalc.recv.frozenPeriods', N'ru', N'Замороженных месяцев (согласованы или окно проекта закрыто)'),
    (N'extcalc.recv.frozenPeriods', N'kz', N'Қатырылған айлар (келісілген немесе жоба терезесі жабық)'),
    (N'extcalc.recv.deferredChanges', N'ru', N'Отложенных изменений источника (применятся после возврата месяца в работу или продления окна)'),
    (N'extcalc.recv.deferredChanges', N'kz', N'Дереккөздің кейінге қалдырылған өзгерістері (ай жұмысқа қайтарылғаннан немесе терезе ұзартылғаннан кейін қолданылады)')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:stream-without-project ── кінець секції ──
-- CALCSUBJ:stream-without-project ── en: рядки потоку без проєкту під вікном проєкту; ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-CALC-0409.calcSubjectPeriodWithoutProject', N'en', N'Month {periodKey} of calculation {code} belongs to no active project: its rows are stored but are neither calculated nor approved. Link the stream to the project of this period or activate the draft project.', 1),
    (N'extcalc.recv.withoutProject', N'en', N'Rows without a project (not calculated, not in reports)', 1),
    (N'extcalc.recv.frozenPeriods', N'en', N'Frozen months (approved or project window closed)', 1),
    (N'extcalc.recv.deferredChanges', N'en', N'Deferred source changes (applied after the month is reopened or the window is extended)', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:stream-without-project ── кінець секції ──
