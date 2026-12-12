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

-- COLL:sec-aud-authz ── ru/kz: AZ-8 невидимі символи в назві й групі методології ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-CALC-0422.methodologyNameInvalidCharacters', N'ru', N'Название методологии содержит невидимые символы (управляющие, смены направления текста, нулевой ширины). Уберите их.'),
    (N'err.ECR-CALC-0422.methodologyNameInvalidCharacters', N'kz', N'Әдістеме атауында көрінбейтін таңбалар бар (басқару, мәтін бағытын өзгерту, нөлдік ені). Оларды алып тастаңыз.'),
    (N'err.ECR-CALC-0422.methodologyGroupInvalidCharacters', N'ru', N'Группа методологии содержит невидимые символы (управляющие, смены направления текста, нулевой ширины). Уберите их.'),
    (N'err.ECR-CALC-0422.methodologyGroupInvalidCharacters', N'kz', N'Әдістеме тобында көрінбейтін таңбалар бар (басқару, мәтін бағытын өзгерту, нөлдік ені). Оларды алып тастаңыз.'),
    (N'methodologyPackage.issue.nameInvalidCharacters', N'ru', N'Название содержит невидимые символы (управляющие, смены направления текста, нулевой ширины).'),
    (N'methodologyPackage.issue.nameInvalidCharacters', N'kz', N'Атауында көрінбейтін таңбалар бар (басқару, мәтін бағытын өзгерту, нөлдік ені).'),
    (N'methodologyPackage.issue.groupInvalidCharacters', N'ru', N'Группа содержит невидимые символы (управляющие, смены направления текста, нулевой ширины).'),
    (N'methodologyPackage.issue.groupInvalidCharacters', N'kz', N'Топта көрінбейтін таңбалар бар (басқару, мәтін бағытын өзгерту, нөлдік ені).')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- COLL:sec-aud-authz ── кінець секції ──

-- COLL:sec-aud-authz ── en; ru/kz - порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-CALC-0422.methodologyNameInvalidCharacters', N'en', N'The methodology name contains invisible characters (control, text direction or zero-width). Remove them.', 1),
    (N'err.ECR-CALC-0422.methodologyGroupInvalidCharacters', N'en', N'The methodology group contains invisible characters (control, text direction or zero-width). Remove them.', 1),
    (N'methodologyPackage.issue.nameInvalidCharacters', N'en', N'The name contains invisible characters (control, text direction or zero-width).', 1),
    (N'methodologyPackage.issue.groupInvalidCharacters', N'en', N'The group contains invisible characters (control, text direction or zero-width).', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:sec-aud-authz ── кінець секції ──
