-- CALCSUBJ:window-closed ── ru/kz: закрите вікно проєкту-власника місяця блокує запуск розрахунку й зміну запису «рік → проєкт-джерело» (project-window, рішення власника 14.12; лише під суворими правилами потоків) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-CALC-0409.calcSubjectRunWindowClosed', N'ru', N'Месяц {periodKey} расчёта {code} относится к проекту {projectCode}, а окно этого проекта закрыто, поэтому запустить расчёт нельзя. Администратор может продлить окно проекта.'),
    (N'err.ECR-CALC-0409.calcSubjectRunWindowClosed', N'kz', N'{code} есебінің {periodKey} айы {projectCode} жобасына жатады, ал бұл жобаның терезесі жабық, сондықтан есепті іске қосуға болмайды. Әкімші жоба терезесін ұзарта алады.'),
    (N'err.ECR-CALC-0409.calcSubjectSourceYearWindowClosed', N'ru', N'Окно проекта {projectCode} закрыто, и месяцы {year} года расчёта {code} больше не пересчитываются ({periods}). Проект-источник этого года нельзя добавить, изменить или удалить. Администратор может продлить окно проекта.'),
    (N'err.ECR-CALC-0409.calcSubjectSourceYearWindowClosed', N'kz', N'{projectCode} жобасының терезесі жабық, сондықтан {code} есебінің {year} жылғы айлары енді қайта есептелмейді ({periods}). Осы жылдың дереккөз-жобасын қосуға, өзгертуге немесе жоюға болмайды. Әкімші жоба терезесін ұзарта алады.'),
    (N'err.ECR-CALC-0409.calcSubjectRunProjectArchived', N'ru', N'Проект {projectCode} находится в архиве; расчёт и смена проекта-источника для его месяцев недоступны. Месяц {periodKey} расчёта {code} относится к этому проекту, поэтому запустить расчёт нельзя.'),
    (N'err.ECR-CALC-0409.calcSubjectRunProjectArchived', N'kz', N'{projectCode} жобасы мұрағатта; оның айлары үшін есептеу мен дереккөз-жобаны ауыстыру қолжетімсіз. {code} есебінің {periodKey} айы осы жобаға жатады, сондықтан есепті іске қосуға болмайды.'),
    (N'err.ECR-CALC-0409.calcSubjectSourceYearOwnerArchived', N'ru', N'Проект {projectCode} находится в архиве; расчёт и смена проекта-источника для его месяцев недоступны. Месяцы {year} года расчёта {code} ({periods}) больше не пересчитываются, поэтому проект-источник этого года нельзя добавить, изменить или удалить.'),
    (N'err.ECR-CALC-0409.calcSubjectSourceYearOwnerArchived', N'kz', N'{projectCode} жобасы мұрағатта; оның айлары үшін есептеу мен дереккөз-жобаны ауыстыру қолжетімсіз. {code} есебінің {year} жылғы айлары ({periods}) енді қайта есептелмейді, сондықтан осы жылдың дереккөз-жобасын қосуға, өзгертуге немесе жоюға болмайды.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:window-closed ── кінець секції ──

-- CALCSUBJ:window-closed ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-CALC-0409.calcSubjectRunWindowClosed', N'en', N'Month {periodKey} of calculation {code} belongs to project {projectCode}, and the window of that project is closed, so the calculation cannot be run. An administrator can extend the project window.', 1),
    (N'err.ECR-CALC-0409.calcSubjectSourceYearWindowClosed', N'en', N'The window of project {projectCode} is closed, and the months of {year} of calculation {code} can no longer be recalculated ({periods}). The source project of this year cannot be added, changed or removed. An administrator can extend the project window.', 1),
    (N'err.ECR-CALC-0409.calcSubjectRunProjectArchived', N'en', N'Project {projectCode} is archived; calculation and changing the source project are not available for its months. Month {periodKey} of calculation {code} belongs to this project, so the calculation cannot be run.', 1),
    (N'err.ECR-CALC-0409.calcSubjectSourceYearOwnerArchived', N'en', N'Project {projectCode} is archived; calculation and changing the source project are not available for its months. The months of {year} of calculation {code} ({periods}) are no longer recalculated, so the source project of this year cannot be added, changed or removed.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:window-closed ── кінець секції ──
