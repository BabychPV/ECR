-- SEC-admin-role-no-scope-hint ── ru/kz: b48 — у формі доступу роль адміністратора всього без поля області ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'security.adminRoleNoScope', N'ru', N'администратор всей системы: действует во всех проектах, область действия не задаётся.'),
    (N'security.adminRoleNoScope', N'kz', N'бүкіл жүйенің әкімшісі: барлық жобада әрекет етеді, әрекет аясы берілмейді.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- SEC-admin-role-no-scope-hint ── кінець секції ──

-- SEC-admin-role-no-scope-hint ── en; ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'security.adminRoleNoScope', N'en', N'administrator of the whole system: applies to all projects, no scope can be set.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- SEC-admin-role-no-scope-hint ── кінець секції ──
