-- PSW:read ── integ-pi-source-wizard lanes 3–5: читання за ролями, пробне читання по місяцях, потік з ролей ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-INT-0422.queryPeriodBoundsMissing', N'en', N'The entity query must use both @PeriodStart and @PeriodEnd: a read without period bounds is not run.', 1),
    (N'err.ECR-INT-0422.roleColumnMissing', N'en', N'The source did not return the selected column "{column}". Check the view or the query and the chosen columns.', 1),
    (N'err.ECR-REQ-0422.sourceColumnsPeriodBounds', N'en', N'The entity query must use both @PeriodStart and @PeriodEnd: a read without period bounds is not run.', 1),
    (N'err.ECR-REQ-0422.dryRunInvalid', N'en', N'Test read: months are yyyy-MM, the first not later than the last, at most {max}; a dictionary can be set only for a Dimension column, one per column.', 1),
    (N'err.ECR-REQ-0422.dryRunNoColumns', N'en', N'The entity has no read method with Key and Start columns yet: choose the columns and their roles first.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-INT-0422.queryPeriodBoundsMissing', N'ru', N'Запрос сущности должен использовать @PeriodStart и @PeriodEnd: чтение без границ периода не выполняется.'),
    (N'err.ECR-INT-0422.queryPeriodBoundsMissing', N'kz', N'Нысан сұрауы @PeriodStart пен @PeriodEnd екеуін де қолдануы керек: кезең шекарасыз оқу орындалмайды.'),
    (N'err.ECR-INT-0422.roleColumnMissing', N'ru', N'Источник не вернул выбранную колонку «{column}». Проверьте вью или запрос и выбранные колонки.'),
    (N'err.ECR-INT-0422.roleColumnMissing', N'kz', N'Дереккөз таңдалған «{column}» бағанын қайтармады. Көріністі немесе сұрауды және таңдалған бағандарды тексеріңіз.'),
    (N'err.ECR-REQ-0422.sourceColumnsPeriodBounds', N'ru', N'Запрос сущности должен использовать @PeriodStart и @PeriodEnd: чтение без границ периода не выполняется.'),
    (N'err.ECR-REQ-0422.sourceColumnsPeriodBounds', N'kz', N'Нысан сұрауы @PeriodStart пен @PeriodEnd екеуін де қолдануы керек: кезең шекарасыз оқу орындалмайды.'),
    (N'err.ECR-REQ-0422.dryRunInvalid', N'ru', N'Пробное чтение: месяцы — yyyy-MM, первый не позже последнего, не более {max}; словарь задаётся только колонке Dimension, по одному на колонку.'),
    (N'err.ECR-REQ-0422.dryRunInvalid', N'kz', N'Сынақ оқу: айлар — yyyy-MM, біріншісі соңғысынан кеш емес, {max}-тан аспайды; сөздік тек Dimension бағанына, бағанға біреуден беріледі.'),
    (N'err.ECR-REQ-0422.dryRunNoColumns', N'ru', N'У сущности ещё нет способа чтения с колонками Key и Start: сначала выберите колонки и их роли.'),
    (N'err.ECR-REQ-0422.dryRunNoColumns', N'kz', N'Нысанда әлі Key және Start бағандары бар оқу тәсілі жоқ: алдымен бағандар мен олардың рөлдерін таңдаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PSW:read ── кінець секції ──
