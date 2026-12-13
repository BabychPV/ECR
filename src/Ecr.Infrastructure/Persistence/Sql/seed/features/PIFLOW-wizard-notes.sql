-- PIFLOW:wizard-notes ── fx-pi-wizard-notes: чернетка на «Sources», місяць пробного читання ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'piWizard.testReadMonthPick', N'en', N'Month to read', 1),
    (N'piWizard.testReadWhole', N'en', N'Read the whole range ({from} – {to}) — slower', 1),
    (N'sources.cards.draft', N'en', N'Draft · not scheduled', 1)
  ) AS v([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'piWizard.testReadMonthPick', N'ru', N'Месяц для чтения'),
    (N'piWizard.testReadMonthPick', N'kz', N'Оқитын ай'),
    (N'piWizard.testReadWhole', N'ru', N'Прочитать весь диапазон ({from} – {to}) — дольше'),
    (N'piWizard.testReadWhole', N'kz', N'Бүкіл аралықты оқу ({from} – {to}) — ұзағырақ'),
    (N'sources.cards.draft', N'ru', N'Черновик · без расписания'),
    (N'sources.cards.draft', N'kz', N'Жоба · кестесіз')
  ) AS v([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PIFLOW:wizard-notes ── кінець секції ──
