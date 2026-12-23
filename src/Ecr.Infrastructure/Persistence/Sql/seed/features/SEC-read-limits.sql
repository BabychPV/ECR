-- SEC:read-limits ── ru/kz: a list of roles or permissions above its limit is refused, not shown in part ──
-- kz is a working translation, to be checked by the terminologist.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-REQ-0422.rolesOverLimit', N'ru', N'Ролей больше, чем {limit}: список ролей нельзя показать целиком, а часть списка не показывается. Удалите лишние роли.'),
    (N'err.ECR-REQ-0422.rolesOverLimit', N'kz', N'Рөлдер саны {limit} шегінен асады: рөлдер тізімін толық көрсету мүмкін емес, ал тізімнің бөлігі көрсетілмейді. Артық рөлдерді жойыңыз.'),
    (N'err.ECR-REQ-0422.permissionsOverLimit', N'ru', N'Прав в каталоге больше, чем {limit}: список прав нельзя показать целиком, а часть списка не показывается. Сообщите разработчику.'),
    (N'err.ECR-REQ-0422.permissionsOverLimit', N'kz', N'Каталогтағы құқықтар саны {limit} шегінен асады: құқықтар тізімін толық көрсету мүмкін емес, ал тізімнің бөлігі көрсетілмейді. Әзірлеушіге хабарлаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- SEC:read-limits ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-REQ-0422.rolesOverLimit', N'en', N'There are more than {limit} roles: the list of roles cannot be shown whole, and a part of it is never shown. Delete the roles you do not need.', 1),
    (N'err.ECR-REQ-0422.permissionsOverLimit', N'en', N'The catalogue has more than {limit} permissions: the list of permissions cannot be shown whole, and a part of it is never shown. Tell the developer.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
