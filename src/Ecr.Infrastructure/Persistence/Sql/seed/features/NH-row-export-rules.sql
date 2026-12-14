-- NH:row-export-rules ── ru/kz: відмови «назви для розрахунків» і запасних імен рядка (no-hardcode-templates); власна порція ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-TMPL-0422.exportNameTooLong', N'ru', N'Имя для расчётов строки {rowKey} содержит {length} символов — больше допустимых {max}.'),
    (N'err.ECR-TMPL-0422.exportNameTooLong', N'kz', N'{rowKey} жолының есептеулерге арналған атауы {length} таңбадан тұрады — рұқсат етілген {max}-дан көп.'),
    (N'err.ECR-TMPL-0422.exportAliasBlank', N'ru', N'Запасное имя строки {rowKey} пустое. Укажите имя или уберите его.'),
    (N'err.ECR-TMPL-0422.exportAliasBlank', N'kz', N'{rowKey} жолының қосалқы атауы бос. Атауды көрсетіңіз немесе алып тастаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- NH:row-export-rules ── кінець секції ──

-- NH:row-export-rules ── en: ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-TMPL-0422.exportNameTooLong', N'en', N'The calculation name of row {rowKey} has {length} characters, more than the allowed {max}.', 1),
    (N'err.ECR-TMPL-0422.exportAliasBlank', N'en', N'A fallback name of row {rowKey} is empty. Enter a name or remove it.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- NH:row-export-rules ── кінець секції ──
