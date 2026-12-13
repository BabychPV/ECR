-- PIFLOW:wizard-resize ── fx-pi-wizard-resize: розтягування вікна майстра «Add PI data» (12.12) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'piWizard.maximize', N'en', N'Maximize window', 1),
    (N'piWizard.restore', N'en', N'Restore window size', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'piWizard.maximize', N'ru', N'Развернуть окно'),
    (N'piWizard.maximize', N'kz', N'Терезені жаю'),
    (N'piWizard.restore', N'ru', N'Вернуть размер окна'),
    (N'piWizard.restore', N'kz', N'Терезе өлшемін қайтару')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PIFLOW:wizard-resize ── кінець секції ──