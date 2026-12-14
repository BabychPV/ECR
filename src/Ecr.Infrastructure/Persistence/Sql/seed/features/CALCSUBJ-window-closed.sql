-- CALCSUBJ:window-closed ── ru/kz: закрите вікно проєкту-власника місяця блокує запуск розрахунку й зміну запису «рік → проєкт-джерело» (project-window, рішення власника 14.12; лише під суворими правилами потоків) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-CALC-0409.calcSubjectRunWindowClosed', N'ru', N'Месяц {periodKey} расчёта {code} относится к проекту {projectCode}, а окно этого проекта закрыто, поэтому запустить расчёт нельзя. Администратор может продлить окно проекта.'),
    (N'err.ECR-CALC-0409.calcSubjectRunWindowClosed', N'kz', N'{code} есебінің {periodKey} айы {projectCode} жобасына жатады, ал бұл жобаның терезесі жабық, сондықтан есепті іске қосуға болмайды. Әкімші жоба терезесін ұзарта алады.'),
    (N'err.ECR-CALC-0409.calcSubjectSourceYearWindowClosed', N'ru', N'Окно проекта {projectCode} закрыто, и месяцы {year} года расчёта {code} больше не пересчитываются ({periods}). Проект-источник этого года нельзя добавить, изменить или удалить. Администратор может продлить окно проекта.'),
    (N'err.ECR-CALC-0409.calcSubjectSourceYearWindowClosed', N'kz', N'{projectCode} жобасының терезесі жабық, сондықтан {code} есебінің {year} жылғы айлары енді қайта есептелмейді ({periods}). Осы жылдың дереккөз-жобасын қосуға, өзгертуге немесе жоюға болмайды. Әкімші жоба терезесін ұзарта алады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:window-closed ── кінець секції ──

-- CALCSUBJ:window-closed ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-CALC-0409.calcSubjectRunWindowClosed', N'en', N'Month {periodKey} of calculation {code} belongs to project {projectCode}, and the window of that project is closed, so the calculation cannot be run. An administrator can extend the project window.', 1),
    (N'err.ECR-CALC-0409.calcSubjectSourceYearWindowClosed', N'en', N'The window of project {projectCode} is closed, and the months of {year} of calculation {code} can no longer be recalculated ({periods}). The source project of this year cannot be added, changed or removed. An administrator can extend the project window.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:window-closed ── кінець секції ──
