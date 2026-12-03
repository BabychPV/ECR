-- METH:registry-scan-warning ── ru/kz: попередження публікації 21а (фільтр довідника без індексу) мовою читача; власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'publish.warning.registryScanUnindexed', N'ru', N'Формула {formula} (позиция {position}): {message}'),
    (N'publish.warning.registryScanUnindexed', N'kz', N'{formula} формуласы ({position}-позиция): {message}')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- METH:registry-scan-warning ── кінець секції ──
-- METH:registry-scan-warning ── en: попередження публікації 21а; ru/kz — порцією METH:registry-scan-warning вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'publish.warning.registryScanUnindexed', N'en', N'Formula {formula} (position {position}): {message}', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- METH:registry-scan-warning ── кінець секції ──
