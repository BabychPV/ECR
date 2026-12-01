-- SEC:document-deputy ── en: заступник власника документа (✎ 01.12, P-1201-DEPUTY); ru/kz — порцією нижче ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'permission.Document.ActAsDeputy', N'en', N'Fill in and submit any document instead of its owner (owner mode)', 1),
    (N'security.roleDates', N'en', N'Role dates', 1),
    (N'security.roleDatesHint', N'en', N'Empty dates: the role has no time limit. The last day is included.', 1),
    (N'security.changeRoleDates', N'en', N'Change', 1),
    (N'security.changeRoleDatesNamed', N'en', N'Change the dates and scope of role {role}', 1),
    (N'security.roleValidFrom', N'en', N'{role}: valid from {date}', 1),
    (N'security.scopeWholeProjectOnly', N'en', N'This role works for whole projects only: limited to sheets or periods it gives no access in owner mode.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- SEC:document-deputy ── кінець секції ──
-- SEC:document-deputy ── ru/kz ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'permission.Document.ActAsDeputy', N'ru', N'Заполнять и подавать любой документ вместо владельца (режим владельца)'),
    (N'permission.Document.ActAsDeputy', N'kz', N'Кез келген құжатты иесінің орнына толтыру және ұсыну (иесі режимі)'),
    (N'security.roleDates', N'ru', N'Срок действия роли'),
    (N'security.roleDates', N'kz', N'Рөлдің қолданылу мерзімі'),
    (N'security.roleDatesHint', N'ru', N'Пустые даты — роль бессрочная. Последний день включён.'),
    (N'security.roleDatesHint', N'kz', N'Күндер бос болса — рөл мерзімсіз. Соңғы күн қоса есептеледі.'),
    (N'security.changeRoleDates', N'ru', N'Изменить'),
    (N'security.changeRoleDates', N'kz', N'Өзгерту'),
    (N'security.changeRoleDatesNamed', N'ru', N'Изменить срок и область роли {role}'),
    (N'security.changeRoleDatesNamed', N'kz', N'{role} рөлінің мерзімі мен аясын өзгерту'),
    (N'security.roleValidFrom', N'ru', N'{role}: действует с {date}'),
    (N'security.roleValidFrom', N'kz', N'{role}: {date} бастап қолданылады'),
    (N'security.scopeWholeProjectOnly', N'ru', N'Эта роль действует только на проекты целиком: с ограничением по листам или периодам она в режиме владельца доступа не даёт.'),
    (N'security.scopeWholeProjectOnly', N'kz', N'Бұл рөл тек тұтас жобаларға қолданылады: парақтармен немесе кезеңдермен шектелсе, иесі режимінде қолжетімділік бермейді.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- SEC:document-deputy ── кінець секції ──