-- NH:export-aliases-too-long ── ru/kz: запасні імена рядка (no-hardcode-templates) довші за межу колонки; власна порція ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-TMPL-0422.exportAliasesTooLong', N'ru', N'Запасные имена строки {rowKey} занимают {length} символов — больше допустимых {max}. Уберите лишние имена.'),
    (N'err.ECR-TMPL-0422.exportAliasesTooLong', N'kz', N'{rowKey} жолының қосалқы атаулары {length} таңба алады — рұқсат етілген {max}-дан көп. Артық атауларды алып тастаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- NH:export-aliases-too-long ── кінець секції ──

-- NH:export-aliases-too-long ── en: ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-TMPL-0422.exportAliasesTooLong', N'en', N'The fallback names of row {rowKey} take {length} characters, more than the allowed {max}. Remove the extra names.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- NH:export-aliases-too-long ── кінець секції ──
