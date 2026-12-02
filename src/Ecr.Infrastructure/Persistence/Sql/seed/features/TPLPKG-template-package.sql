-- TPLPKG:template-package ── ru/kz: пакет шаблону ecr-template-package (експорт/імпорт), DESIGN-TEMPLATE-PACKAGE-2026-12-02 ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-AUTH-0403.templateExportRegistries', N'ru', N'Шаблон ссылается на справочники, которые вам нельзя просматривать: пакет не выгружен.'),
    (N'err.ECR-AUTH-0403.templateExportRegistries', N'kz', N'Үлгі сізге қарауға рұқсат етілмеген анықтамалықтарға сілтейді: пакет түсірілмеді.'),
    (N'audit.eventLabel.TemplatePackageExported', N'ru', N'Шаблон выгружен пакетом'),
    (N'audit.eventLabel.TemplatePackageExported', N'kz', N'Үлгі пакетпен түсірілді')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- TPLPKG:template-package ── кінець секції ──

-- TPLPKG:template-package ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-AUTH-0403.templateExportRegistries', N'en', N'The template refers to registries you are not allowed to view: the package was not exported.', 1),
    (N'audit.eventLabel.TemplatePackageExported', N'en', N'Template exported as a package', 1)
    -- ru/kz — окремою порцією `TPLPKG:template-package` вище.
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- TPLPKG:template-package ── кінець секції ──
