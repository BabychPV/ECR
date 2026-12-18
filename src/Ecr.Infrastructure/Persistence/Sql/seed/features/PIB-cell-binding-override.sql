-- PIB:cell-binding-override ── ru/kz: D-603 крок 5 — ручне значення замість PI (журнал); власна порція ──
-- ⚠ Окремий файл, а не PIB-cell-binding.sql: туди дописують кроки 3–4 (паралельні lane) — без конфлікту злиття.
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'audit.originLabel.SourceOverride', N'ru', N'Ручное значение вместо PI'),
    (N'audit.originLabel.SourceOverride', N'kz', N'PI орнына қолмен енгізілген мән'),
    (N'audit.originLabel.SourceRestored', N'ru', N'Возвращено значение PI'),
    (N'audit.originLabel.SourceRestored', N'kz', N'PI мәні қайтарылды')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PIB:cell-binding-override ── кінець секції ──
-- PIB:cell-binding-override ── en: D-603 крок 5 — ручне значення замість PI; ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'audit.originLabel.SourceOverride', N'en', N'Manual value instead of PI', 1),
    (N'audit.originLabel.SourceRestored', N'en', N'PI value restored', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PIB:cell-binding-override ── кінець секції ──
-- PIB:cell-binding-override ── D-603 крок 5: підпис права Document.OverrideFormula — тепер і для PI (старе → нове) ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'permission.Document.OverrideFormula', N'en',
     N'Replace a formula result with a manual value',
     N'Replace a calculated value (formula/PI)'),
    (N'permission.Document.OverrideFormula', N'ru',
     N'Заменять результат формулы ручным значением',
     N'Заменять вычисленное значение (формула/PI)'),
    (N'permission.Document.OverrideFormula', N'kz',
     N'Формула нәтижесін қолмен енгізілген мәнмен ауыстыру',
     N'Есептелген мәнді ауыстыру (формула/PI)')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- PIB:cell-binding-override ── кінець секції ──
