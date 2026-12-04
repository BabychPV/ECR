-- RDS:report-datasets-sibling ── en: приєднання «інша таблиця документа» (PLAN.md 14.2); ru/kz — порцією нижче ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'reportDatasets.joins.kind.templateTable',   N'en', N'Another table of the document', 1),
    (N'reportDatasets.joins.sheet',                N'en', N'Sheet code', 1),
    (N'reportDatasets.joins.templateTableHint',    N'en', N'A table of the same template. Rows are matched inside the same document and period, so the keys only need to tell rows apart there (for example _RowKey or a pair of columns).', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- RDS:report-datasets-sibling ── кінець секції ──
-- RDS:report-datasets-sibling ── ru/kz: ті самі ключі; en — порцією вище ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'reportDatasets.joins.kind.templateTable',   N'ru', N'Другая таблица документа'),
    (N'reportDatasets.joins.kind.templateTable',   N'kz', N'Құжаттың басқа кестесі'),
    (N'reportDatasets.joins.sheet',                N'ru', N'Код листа'),
    (N'reportDatasets.joins.sheet',                N'kz', N'Парақ коды'),
    (N'reportDatasets.joins.templateTableHint',    N'ru', N'Таблица того же шаблона. Строки сопоставляются внутри одного документа и периода, поэтому ключи должны различать строки только там (например, _RowKey или пара колонок).'),
    (N'reportDatasets.joins.templateTableHint',    N'kz', N'Сол үлгінің кестесі. Жолдар бір құжат пен бір кезең ішінде сәйкестендіріледі, сондықтан кілттер жолдарды тек сол жерде ажыратуы керек (мысалы, _RowKey немесе бағандар жұбы).')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- RDS:report-datasets-sibling ── кінець секції ──
