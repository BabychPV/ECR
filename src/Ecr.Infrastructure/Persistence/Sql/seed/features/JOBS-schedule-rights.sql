-- JOBS:schedule-rights ── ✎ огляд #1307 (integ-job-windows-screen): окреме право зміни часу фонових задач і вікна викладки ──
-- Право `System.ManageJobSchedules` (рядок каталогу — у 00-prelude.sql, секція JOBS:schedule-rights; тут лише назви): з вбудованих
-- ролей його бере лише `SystemAdministrator` — шаблоном `%` у 00-prelude.sql; явної пари й роздачі в цьому файлі немає (сторож
-- SeedTests). `System.RunJob` вікон більше не змінює (власні ролі — docs/release-notes/job-windows.md).
-- Вікна викладки майданчика — дані (`sys_ecr.SystemSetting` `Jobs.DeploymentWindows`, початкове — `Jobs:DeploymentWindows`),
-- редагуються на вкладці «Schedules». ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'permission.System.ManageJobSchedules', N'en', N'Change background job times and deployment windows', 1),
    (N'jobWindows.deploymentTitle', N'en', N'Deployment windows', 1),
    (N'jobWindows.deploymentHint', N'en', N'Times when the services of the site may be stopped for an update (server local time). A job time that overlaps them is marked with a warning; saving is still allowed.', 1),
    (N'jobWindows.deploymentNone', N'en', N'No deployment windows are set.', 1),
    (N'jobWindows.deploymentChange', N'en', N'Change deployment windows…', 1),
    (N'jobWindows.deploymentDialogTitle', N'en', N'Change deployment windows', 1),
    (N'jobWindows.deploymentLabel', N'en', N'Windows (HH:mm-HH:mm, comma-separated)', 1),
    (N'jobWindows.deploymentFieldHint', N'en', N'Server local time; a window may cross midnight; at most {max} windows. Leave empty if the site has no deployment windows.', 1),
    (N'jobWindows.deploymentInvalid', N'en', N'Enter windows HH:mm-HH:mm separated by commas, each with different start and end, at most {max}.', 1),
    (N'jobWindows.deploymentSaved', N'en', N'Deployment windows are saved.', 1),
    (N'err.ECR-REQ-0422.deploymentWindowsInvalid', N'en', N'Deployment windows must be HH:mm-HH:mm separated by commas, each with different start and end, at most {max} (got "{value}").', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- JOBS:schedule-rights ── ru/kz ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'permission.System.ManageJobSchedules', N'ru', N'Изменение времени фоновых задач и окон выкладки'),
    (N'permission.System.ManageJobSchedules', N'kz', N'Фондық тапсырмалар уақытын және жаңарту терезелерін өзгерту'),
    (N'jobWindows.deploymentTitle', N'ru', N'Окна выкладки'),
    (N'jobWindows.deploymentTitle', N'kz', N'Жаңарту терезелері'),
    (N'jobWindows.deploymentHint', N'ru', N'Время, когда службы площадки могут быть остановлены для обновления (местное время сервера). Время задачи, пересекающее их, помечается предупреждением; сохранить всё равно можно.'),
    (N'jobWindows.deploymentHint', N'kz', N'Алаң қызметтері жаңарту үшін тоқтатылуы мүмкін уақыт (сервердің жергілікті уақыты). Олармен қиылысатын тапсырма уақыты ескертумен белгіленеді; бәрібір сақтауға болады.'),
    (N'jobWindows.deploymentNone', N'ru', N'Окна выкладки не заданы.'),
    (N'jobWindows.deploymentNone', N'kz', N'Жаңарту терезелері берілмеген.'),
    (N'jobWindows.deploymentChange', N'ru', N'Изменить окна выкладки…'),
    (N'jobWindows.deploymentChange', N'kz', N'Жаңарту терезелерін өзгерту…'),
    (N'jobWindows.deploymentDialogTitle', N'ru', N'Изменить окна выкладки'),
    (N'jobWindows.deploymentDialogTitle', N'kz', N'Жаңарту терезелерін өзгерту'),
    (N'jobWindows.deploymentLabel', N'ru', N'Окна (HH:mm-HH:mm через запятую)'),
    (N'jobWindows.deploymentLabel', N'kz', N'Терезелер (HH:mm-HH:mm үтір арқылы)'),
    (N'jobWindows.deploymentFieldHint', N'ru', N'Местное время сервера; окно может переходить через полночь; не больше {max} окон. Оставьте пустым, если у площадки нет окон выкладки.'),
    (N'jobWindows.deploymentFieldHint', N'kz', N'Сервердің жергілікті уақыты; терезе түн ортасынан өте алады; {max} терезеден аспайды. Алаңда жаңарту терезелері болмаса, бос қалдырыңыз.'),
    (N'jobWindows.deploymentInvalid', N'ru', N'Введите окна HH:mm-HH:mm через запятую, у каждого разные начало и конец, не больше {max}.'),
    (N'jobWindows.deploymentInvalid', N'kz', N'Терезелерді HH:mm-HH:mm түрінде үтір арқылы енгізіңіз, әрқайсысының басы мен соңы әртүрлі, {max} аспайды.'),
    (N'jobWindows.deploymentSaved', N'ru', N'Окна выкладки сохранены.'),
    (N'jobWindows.deploymentSaved', N'kz', N'Жаңарту терезелері сақталды.'),
    (N'err.ECR-REQ-0422.deploymentWindowsInvalid', N'ru', N'Окна выкладки — HH:mm-HH:mm через запятую, у каждого разные начало и конец, не больше {max} (получено «{value}»).'),
    (N'err.ECR-REQ-0422.deploymentWindowsInvalid', N'kz', N'Жаңарту терезелері — үтір арқылы HH:mm-HH:mm, әрқайсысының басы мен соңы әртүрлі, {max} аспайды (алынғаны «{value}»).')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- JOBS:schedule-rights ── кінець секції ──
