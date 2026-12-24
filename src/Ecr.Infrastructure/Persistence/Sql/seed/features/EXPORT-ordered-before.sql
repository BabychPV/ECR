
-- EXPORT:ordered-before ── ru/kz: an export queued by an older version of the application is refused ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-EXP-0422', N'ru', N'Файл не создан: этот экспорт заказан в прежней версии системы. Выполните экспорт документа ещё раз.'),
    (N'err.ECR-EXP-0422', N'kz', N'Файл жасалмады: бұл экспортқа жүйенің бұрынғы нұсқасында тапсырыс берілген. Құжатты қайта экспорттаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- EXPORT:ordered-before ── кінець секції ──

-- EXPORT:ordered-before ── en; ru/kz - порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-EXP-0422', N'en', N'The file was not made: this export was ordered in an earlier version of the system. Export the document again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- EXPORT:ordered-before ── кінець секції ──
