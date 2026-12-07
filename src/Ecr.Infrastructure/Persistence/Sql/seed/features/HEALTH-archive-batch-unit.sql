-- HEALTH:archive-batch-unit ── «Archive batch size» на /admin/health показувало голе число (C-08): одиниця — рядки ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'health.database.archiveBatchSize', N'en', N'Archive batch size', N'Archive batch size (rows)'),
    (N'health.database.archiveBatchSize', N'ru', N'Размер пакета архивации', N'Размер пакета архивации (строк)'),
    (N'health.database.archiveBatchSize', N'kz', N'Мұрағаттау бумасының өлшемі', N'Мұрағаттау бумасының өлшемі (жол)')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- HEALTH:archive-batch-unit ── кінець секції ──
