-- CALCSUBJ:period-reopen ── ✎ project-window (етап 4, §7.6; рішення 10-A): право «Повертати погоджений місяць потоку в роботу» ──
-- Глобальне (`PermissionScopes.Global`), не небезпечне (0) — як `Calculation.RecalculateApprovedDependents`: жоден шаблон
-- вбудованих ролей, крім `%` системного адміністратора, його не покриває; решті ролей адміністратор видає свідомо. Кожне
-- застосування — обов'язкова причина й запис у журнал структурних змін (`CalcSubjectPeriod` / `Reopen`).
-- ⚠ Каталог прав і роздача `%` стоять у прелюдії, тобто ДО цього файла: тому тут і рядок каталогу, і явна пара для
-- вбудованого `SystemAdministrator` (інакше на свіжій базі він отримав би право лише з другого старту).
MERGE sec.Permission AS t
USING (VALUES
  (N'Calculation.ReopenSubjectPeriod', N'Calculation', 0)
) AS s (Code, [Group], IsDangerous)
ON t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (Code, [Group], NameL10n, IsDangerous)
     VALUES (s.Code, s.[Group], N'{"en":"' + s.Code + N'"}', s.IsDangerous);
GO
MERGE sec.RolePermission AS t
USING (
    SELECT r.Id AS RoleId, p.Code AS PermissionCode
    FROM sec.Role AS r
    JOIN sec.Permission AS p ON p.Code = N'Calculation.ReopenSubjectPeriod' AND p.IsDangerous = 0
    WHERE r.Code = N'SystemAdministrator' AND r.IsBuiltIn = 1
) AS s
ON t.RoleId = s.RoleId AND t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (RoleId, PermissionCode) VALUES (s.RoleId, s.PermissionCode);
GO
-- CALCSUBJ:period-reopen ── кінець секції ──
-- CALCSUBJ:period-reopen ── ru/kz: повернення погодженого місяця потоку в роботу (project-window, етап 4, §7.6); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'permission.Calculation.ReopenSubjectPeriod', N'ru', N'Возвращать согласованный месяц потока в работу'),
    (N'permission.Calculation.ReopenSubjectPeriod', N'kz', N'Ағынның келісілген айын жұмысқа қайтару'),
    (N'err.ECR-REQ-0422.calcSubjectReopenReasonRequired', N'ru', N'Укажите причину возврата месяца в работу (до {max} символов).'),
    (N'err.ECR-REQ-0422.calcSubjectReopenReasonRequired', N'kz', N'Айды жұмысқа қайтару себебін көрсетіңіз ({max} таңбаға дейін).'),
    (N'err.ECR-CALC-0409.calcSubjectPeriodNotApproved', N'ru', N'Период {periodKey} расчёта {code} не согласован: возвращать в работу нечего.'),
    (N'err.ECR-CALC-0409.calcSubjectPeriodNotApproved', N'kz', N'{code} есебінің {periodKey} кезеңі келісілмеген: жұмысқа қайтаратын ештеңе жоқ.'),
    (N'err.ECR-CALC-0409.calcSubjectReopenNoOwner', N'ru', N'Месяц {periodKey} расчёта {code} не относится ровно к одному проекту, поэтому вернуть его в работу нельзя. Проверьте привязки потока к проектам.'),
    (N'err.ECR-CALC-0409.calcSubjectReopenNoOwner', N'kz', N'{code} есебінің {periodKey} айы дәл бір жобаға жатпайды, сондықтан оны жұмысқа қайтаруға болмайды. Ағынның жобаларға байланыстарын тексеріңіз.'),
    (N'err.ECR-CALC-0409.calcSubjectReopenOutsideWindow', N'ru', N'Месяц {periodKey} расчёта {code} относится к проекту {projectCode}, а окно этого проекта закрыто. Сначала продлите окно проекта.'),
    (N'err.ECR-CALC-0409.calcSubjectReopenOutsideWindow', N'kz', N'{code} есебінің {periodKey} айы {projectCode} жобасына жатады, ал бұл жобаның терезесі жабық. Алдымен жоба терезесін ұзартыңыз.'),
    (N'err.ECR-CALC-0409.calcSubjectReopenOwnerArchived', N'ru', N'Месяц {periodKey} расчёта {code} относится к проекту {projectCode}, который находится в архиве: вернуть месяц в работу нельзя.'),
    (N'err.ECR-CALC-0409.calcSubjectReopenOwnerArchived', N'kz', N'{code} есебінің {periodKey} айы мұрағаттағы {projectCode} жобасына жатады: айды жұмысқа қайтаруға болмайды.'),
    (N'flaring.reopen', N'ru', N'Вернуть в работу'),
    (N'flaring.reopen', N'kz', N'Жұмысқа қайтару'),
    (N'flaring.reopenTitle', N'ru', N'Вернуть {period} расчёта {name} в работу?'),
    (N'flaring.reopenTitle', N'kz', N'{name} есебінің {period} кезеңін жұмысқа қайтару керек пе?'),
    (N'flaring.reopenText', N'ru', N'Месяц снова станет открытым: его можно пересчитать, а следующая синхронизация потока применит отложенные изменения источника. Когда числа будут окончательными, согласуйте его снова.'),
    (N'flaring.reopenText', N'kz', N'Ай қайтадан ашық болады: оны қайта есептеуге болады, ал ағынның келесі синхрондауы дереккөздің кейінге қалдырылған өзгерістерін қолданады. Сандар түпкілікті болғанда, оны қайта келісіңіз.'),
    (N'flaring.reopenReason', N'ru', N'Причина'),
    (N'flaring.reopenReason', N'kz', N'Себеп'),
    (N'flaring.reopenReasonHint', N'ru', N'Сохраняется в журнале аудита вместе с вашим именем.'),
    (N'flaring.reopenReasonHint', N'kz', N'Аудит журналында сіздің атыңызбен бірге сақталады.'),
    (N'flaring.reopenReasonNeeded', N'ru', N'Укажите причину'),
    (N'flaring.reopenReasonNeeded', N'kz', N'Себепті көрсетіңіз'),
    (N'flaring.reopened', N'ru', N'{period} возвращён в работу'),
    (N'flaring.reopened', N'kz', N'{period} жұмысқа қайтарылды')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:period-reopen ── кінець секції ──
-- CALCSUBJ:period-reopen ── en: повернення погодженого місяця потоку в роботу (project-window, етап 4, §7.6); ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'permission.Calculation.ReopenSubjectPeriod', N'en', N'Return an approved stream month to work', 1),
    (N'err.ECR-REQ-0422.calcSubjectReopenReasonRequired', N'en', N'Enter the reason for returning the month to work (up to {max} characters).', 1),
    (N'err.ECR-CALC-0409.calcSubjectPeriodNotApproved', N'en', N'Period {periodKey} of calculation {code} is not approved: there is nothing to return to work.', 1),
    (N'err.ECR-CALC-0409.calcSubjectReopenNoOwner', N'en', N'Month {periodKey} of calculation {code} does not belong to exactly one project, so it cannot be returned to work. Check the project links of the stream.', 1),
    (N'err.ECR-CALC-0409.calcSubjectReopenOutsideWindow', N'en', N'Month {periodKey} of calculation {code} belongs to project {projectCode}, and the window of that project is closed. Extend the project window first.', 1),
    (N'err.ECR-CALC-0409.calcSubjectReopenOwnerArchived', N'en', N'Month {periodKey} of calculation {code} belongs to project {projectCode}, which is archived: the month cannot be returned to work.', 1),
    (N'flaring.reopen', N'en', N'Return to work', 1),
    (N'flaring.reopenTitle', N'en', N'Return {period} of {name} to work?', 1),
    (N'flaring.reopenText', N'en', N'The month becomes open again: it can be recalculated, and the next stream sync applies the source changes that were held back. Approve it again when the numbers are final.', 1),
    (N'flaring.reopenReason', N'en', N'Reason', 1),
    (N'flaring.reopenReasonHint', N'en', N'Saved in the audit log together with your name.', 1),
    (N'flaring.reopenReasonNeeded', N'en', N'Enter the reason', 1),
    (N'flaring.reopened', N'en', N'{period} returned to work', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:period-reopen ── кінець секції ──
