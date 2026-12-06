-- SEC-admin-role-unscoped ── ru/kz: b48 — роль адміністратора всього (Document.AdministerAll) областю не звужується ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-REQ-0422.administratorRoleUnscoped', N'ru', N'Роль «{code}» — администратор всей системы: её нельзя ограничить проектами, листами или периодами. Назначьте её без области действия.'),
    (N'err.ECR-REQ-0422.administratorRoleUnscoped', N'kz', N'«{code}» рөлі — бүкіл жүйенің әкімшісі: оны жобалармен, парақтармен немесе кезеңдермен шектеуге болмайды. Оны әрекет аясынсыз тағайындаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- SEC-admin-role-unscoped ── кінець секції ──

-- SEC-admin-role-unscoped ── en; ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-REQ-0422.administratorRoleUnscoped', N'en', N'Role "{code}" is the administrator of the whole system: it cannot be limited to projects, sheets or periods. Assign it without a scope.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- SEC-admin-role-unscoped ── кінець секції ──
