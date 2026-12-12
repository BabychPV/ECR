-- XLS:import-formula-result ── ru/kz: аудит 2026-12 CNT-1 — імпорт xlsx не обчислює формули; формула без збереженого результату — відмова комірки; власна порція ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-CELL-0422.importFormulaWithoutResult', N'ru', N'В ячейке формула без сохранённого результата. Откройте файл в Excel, сохраните его и импортируйте снова.'),
    (N'err.ECR-CELL-0422.importFormulaWithoutResult', N'kz', N'Ұяшықта сақталған нәтижесі жоқ формула бар. Файлды Excel-де ашып, сақтаңыз да, қайта импорттаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- XLS:import-formula-result ── кінець секції ──
-- XLS:import-formula-result ── en: аудит 2026-12 CNT-1, відмова комірки перегляду імпорту (область 1); ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-CELL-0422.importFormulaWithoutResult', N'en', N'The cell holds a formula without a saved result. Open the file in Excel, save it and import it again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- XLS:import-formula-result ── кінець секції ──
