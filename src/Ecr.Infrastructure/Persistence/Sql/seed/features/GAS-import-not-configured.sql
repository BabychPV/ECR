-- GAS:import-not-configured ── ru/kz: імпорт складу газу без налаштувань (no-hardcode-sources AC-2) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'gasComposition.import.reason.notConfigured', N'ru', N'Импорт не настроен: задайте {key} в настройках площадки — источник не читался.'),
    (N'gasComposition.import.reason.notConfigured', N'kz', N'Импорт бапталмаған: алаң баптауларында {key} мәнін беріңіз — дереккөз оқылмады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO

INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'gasComposition.import.reason.notConfigured', N'en', N'The import is not configured: set {key} in the site settings — the source was not read.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- GAS:import-not-configured ── кінець секції ──
