-- COLL:sec-aud-authz ── ru/kz: AZ-1 перегляд скрипта читає джерело даних, до якого в читача немає доступу ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-AUTH-0403.scriptPreviewRegistryDenied', N'ru', N'Просмотр недоступен: скрипт читает справочник, доступ к которому вам запрещён.'),
    (N'err.ECR-AUTH-0403.scriptPreviewRegistryDenied', N'kz', N'Алдын ала қарау мүмкін емес: скрипт сізге қолжетімділігі тыйым салынған анықтамалықты оқиды.'),
    (N'err.ECR-AUTH-0403.scriptPreviewSourceDocumentDenied', N'ru', N'Просмотр недоступен: скрипт читает значения документа-источника (DOCVALUE), который вам недоступен.'),
    (N'err.ECR-AUTH-0403.scriptPreviewSourceDocumentDenied', N'kz', N'Алдын ала қарау мүмкін емес: скрипт сізге қолжетімсіз дереккөз құжатының (DOCVALUE) мәндерін оқиды.'),
    (N'err.ECR-AUTH-0403.scriptPreviewStreamDenied', N'ru', N'Просмотр недоступен: скрипт читает справочные потоки (STREAMVALUE), а для них нужно право Calculation.View во всех проектах.'),
    (N'err.ECR-AUTH-0403.scriptPreviewStreamDenied', N'kz', N'Алдын ала қарау мүмкін емес: скрипт анықтамалық ағындарды (STREAMVALUE) оқиды, олар үшін барлық жобаларда Calculation.View құқығы қажет.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- COLL:sec-aud-authz ── кінець секції ──

-- COLL:sec-aud-authz ── en; ru/kz - порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-AUTH-0403.scriptPreviewRegistryDenied', N'en', N'Preview is unavailable: the script reads a registry you are denied access to.', 1),
    (N'err.ECR-AUTH-0403.scriptPreviewSourceDocumentDenied', N'en', N'Preview is unavailable: the script reads values of a source document (DOCVALUE) you cannot access.', 1),
    (N'err.ECR-AUTH-0403.scriptPreviewStreamDenied', N'en', N'Preview is unavailable: the script reads reference streams (STREAMVALUE), which require the Calculation.View permission in all projects.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:sec-aud-authz ── кінець секції ──

-- COLL:sec-aud-authz ── ru/kz: AZ-2 право адміністратора всього не додається ролі з призначеннями з областю ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-REQ-0422.administratorRoleHasScopedAssignments', N'ru', N'Роль «{code}» назначена с областью действия ({count}). Право Document.AdministerAll сняло бы с этих назначений область и сделало бы их администраторами всей системы. Сначала снимите область с назначений или выдайте отдельную роль без области.'),
    (N'err.ECR-REQ-0422.administratorRoleHasScopedAssignments', N'kz', N'«{code}» рөлі әрекет аясымен тағайындалған ({count}). Document.AdministerAll құқығы бұл тағайындаулардан аясын алып тастап, оларды бүкіл жүйенің әкімшісі етер еді. Алдымен тағайындаулардан аясын алып тастаңыз немесе аясыз бөлек рөл беріңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- COLL:sec-aud-authz ── кінець секції ──

-- COLL:sec-aud-authz ── en; ru/kz - порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-REQ-0422.administratorRoleHasScopedAssignments', N'en', N'Role "{code}" is assigned with a scope ({count}). The Document.AdministerAll permission would drop the scope of those assignments and make them administrators of the whole system. Remove the scope from the assignments first, or grant a separate role without a scope.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:sec-aud-authz ── кінець секції ──
