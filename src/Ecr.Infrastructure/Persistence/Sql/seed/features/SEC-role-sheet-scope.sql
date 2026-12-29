-- SEC:role-sheet-scope ── P-1201-LIMITS: заступник і супервізор на окремі аркуші й місяці (✎ 02.12); ru/kz — порцією нижче ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'security.scopeDocumentRoleHint', N'en', N'With sheets or periods chosen, in owner-mode projects this role sees, fills in, submits, approves and reopens only them. Periods: from and to; the same value in both is one period.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'security.scopeDocumentRoleHint', N'ru', N'Если выбраны листы или периоды, в проектах режима владельца эта роль видит, заполняет, подаёт, согласует и возвращает в работу только их. Периоды: с и по; одно значение в обоих полях — один период.'),
    (N'security.scopeDocumentRoleHint', N'kz', N'Парақтар немесе кезеңдер таңдалса, иесі режиміндегі жобаларда бұл рөл тек соларды көреді, толтырады, ұсынады, келіседі және жұмысқа қайтарады. Кезеңдер: басы және соңы; екі өрісте бірдей мән — бір кезең.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- Прибраний ключ: роль більше не «лише на проєкти цілком».
INSERT INTO #UiRemoved ([Key], Lang, OldVal)
SELECT v.[Key], v.Lang, v.OldVal
  FROM (VALUES
    (N'security.scopeWholeProjectOnly', N'en', N'This role works for whole projects only: limited to sheets or periods it gives no access in owner mode.'),
    (N'security.scopeWholeProjectOnly', N'ru', N'Эта роль действует только на проекты целиком: с ограничением по листам или периодам она в режиме владельца доступа не даёт.'),
    (N'security.scopeWholeProjectOnly', N'kz', N'Бұл рөл тек тұтас жобаларға қолданылады: парақтармен немесе кезеңдермен шектелсе, иесі режимінде қолжетімділік бермейді.')
       ) AS v ([Key], Lang, OldVal);
GO
-- SEC:role-sheet-scope ── кінець секції ──
