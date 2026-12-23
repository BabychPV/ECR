-- GRID:conflict-parts ── the version-conflict panel for a cleared cell whose value is divided between permits (`409 ECR-CELL-0409`, `theirParts`) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.conflictParts', N'ru', N'{row}, {column}: значение разделено между разрешениями ({parts}). Если очистить ячейку, эти части тоже удалятся. «Оставить мои» — очистить, «Отменить мои» — сохранить части.'),
    (N'grid.conflictParts', N'kz', N'{row}, {column}: мән рұқсаттар арасында бөлінген ({parts}). Ұяшықты тазаласаңыз, бұл бөліктер де жойылады. «Менікін қалдыру» — тазалау, «Менікін тастау» — бөліктерді сақтау.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.conflictParts', N'en', N'{row}, {column}: the value is divided between permits ({parts}). Clearing the cell removes these parts too. «Keep mine» clears it, «Discard mine» keeps the parts.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- GRID:conflict-parts ── end of section ──
