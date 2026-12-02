-- TPLPKG:template-package ── ru/kz: пакет шаблону ecr-template-package (експорт/імпорт), DESIGN-TEMPLATE-PACKAGE-2026-12-02 ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-AUTH-0403.templateExportRegistries', N'ru', N'Шаблон ссылается на справочники, которые вам нельзя просматривать: пакет не выгружен.'),
    (N'err.ECR-AUTH-0403.templateExportRegistries', N'kz', N'Үлгі сізге қарауға рұқсат етілмеген анықтамалықтарға сілтейді: пакет түсірілмеді.'),
    (N'audit.eventLabel.TemplatePackageExported', N'ru', N'Шаблон выгружен пакетом'),
    (N'audit.eventLabel.TemplatePackageExported', N'kz', N'Үлгі пакетпен түсірілді'),
    (N'permission.Template.Import', N'ru', N'Импортировать пакет шаблона'),
    (N'permission.Template.Import', N'kz', N'Үлгі пакетін импорттау'),
    (N'err.ECR-REQ-0422.templatePackageFormat', N'ru', N'Файл не является пакетом шаблона ecr-template-package поддерживаемой версии.'),
    (N'err.ECR-REQ-0422.templatePackageFormat', N'kz', N'Файл қолдау көрсетілетін нұсқадағы ecr-template-package үлгі пакеті емес.'),
    (N'err.ECR-REQ-0422.templatePackageLimit', N'ru', N'Пакет превышает предел «{limit}»: {actual} при максимуме {max}.'),
    (N'err.ECR-REQ-0422.templatePackageLimit', N'kz', N'Пакет «{limit}» шегінен асады: {actual}, ең көбі {max}.'),
    (N'err.ECR-TMPL-0409.templateImportPlanStale', N'ru', N'План импорта устарел: данные изменились после проверки. Просмотрите новый отчёт; ничего не записано.'),
    (N'err.ECR-TMPL-0409.templateImportPlanStale', N'kz', N'Импорт жоспары ескірді: тексерістен кейін деректер өзгерді. Жаңа есепті қараңыз; ештеңе жазылмады.'),
    (N'err.ECR-TMPL-0422.templateImportBlocked', N'ru', N'Импорт шаблона отклонён: блокеров — {count}. Ничего не записано.'),
    (N'err.ECR-TMPL-0422.templateImportBlocked', N'kz', N'Үлгі импорты қабылданбады: бөгеттер саны — {count}. Ештеңе жазылмады.'),
    (N'err.ECR-TMPL-0422.templateImportReferenceMissing', N'ru', N'Пакет ссылается на {kind} «{code}», которого нет. Ничего не записано.'),
    (N'err.ECR-TMPL-0422.templateImportReferenceMissing', N'kz', N'Пакет жоқ {kind} «{code}» нысанына сілтейді. Ештеңе жазылмады.'),
    (N'err.ECR-TMPL-0409.templateImportBusy', N'ru', N'Шаблон «{code}» сейчас импортируется другим запросом. Повторите попытку.'),
    (N'err.ECR-TMPL-0409.templateImportBusy', N'kz', N'«{code}» үлгісі қазір басқа сұраумен импортталуда. Қайталап көріңіз.'),
    (N'audit.eventLabel.TemplatePackageImported', N'ru', N'Шаблон импортирован из пакета'),
    (N'audit.eventLabel.TemplatePackageImported', N'kz', N'Үлгі пакеттен импортталды'),
    (N'err.ECR-REQ-0429.tooManyTemplateImports', N'ru', N'Слишком много запросов импорта шаблона за короткое время. Подождите и повторите.'),
    (N'err.ECR-REQ-0429.tooManyTemplateImports', N'kz', N'Қысқа уақытта үлгі импортына сұраулар тым көп. Күте тұрып, қайталаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- TPLPKG:template-package ── кінець секції ──

-- TPLPKG:template-package ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-AUTH-0403.templateExportRegistries', N'en', N'The template refers to registries you are not allowed to view: the package was not exported.', 1),
    (N'audit.eventLabel.TemplatePackageExported', N'en', N'Template exported as a package', 1),
    (N'permission.Template.Import', N'en', N'Import template packages', 1),
    (N'err.ECR-REQ-0422.templatePackageFormat', N'en', N'The file is not an ecr-template-package of a supported version.', 1),
    (N'err.ECR-REQ-0422.templatePackageLimit', N'en', N'The package exceeds the limit "{limit}": {actual} where the maximum is {max}.', 1),
    (N'err.ECR-TMPL-0409.templateImportPlanStale', N'en', N'The import plan is out of date: data changed after the check. Review the new report; nothing was written.', 1),
    (N'err.ECR-TMPL-0422.templateImportBlocked', N'en', N'Template import rejected: {count} blocker(s). Nothing was written.', 1),
    (N'err.ECR-TMPL-0422.templateImportReferenceMissing', N'en', N'The package refers to {kind} "{code}", which does not exist. Nothing was written.', 1),
    (N'err.ECR-TMPL-0409.templateImportBusy', N'en', N'Template "{code}" is being imported by another request. Try again.', 1),
    (N'audit.eventLabel.TemplatePackageImported', N'en', N'Template imported from a package', 1),
    (N'err.ECR-REQ-0429.tooManyTemplateImports', N'en', N'Too many template import requests in a short time. Wait a moment and try again.', 1)
    -- ru/kz — окремою порцією `TPLPKG:template-package` вище.
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- TPLPKG:template-package ── кінець секції ──

-- TPLPKG:template-package ── прибрані ключі: типи й групи дозволів тепер пишуться імпортом, відмови «запис недоступний» немає ──
INSERT INTO #UiRemoved ([Key], Lang, OldVal)
SELECT v.[Key], v.Lang, v.OldVal
  FROM (VALUES
    (N'err.ECR-TMPL-0422.templateImportDependencyWriteUnavailable', N'en', N'Creating or extending registries and permit types during import is not available yet ({codes}): create them manually or withdraw the consent. Nothing was written.'),
    (N'err.ECR-TMPL-0422.templateImportDependencyWriteUnavailable', N'ru', N'Создание и дополнение справочников и типов разрешений при импорте пока недоступно ({codes}): создайте их вручную или снимите согласие. Ничего не записано.'),
    (N'err.ECR-TMPL-0422.templateImportDependencyWriteUnavailable', N'kz', N'Импорт кезінде анықтамалықтар мен рұқсат түрлерін құру және толықтыру әзірге қолжетімсіз ({codes}): оларды қолмен құрыңыз немесе келісімді алып тастаңыз. Ештеңе жазылмады.')
       ) AS v ([Key], Lang, OldVal)
OPTION (RECOMPILE);
GO
-- TPLPKG:template-package ── кінець секції ──
