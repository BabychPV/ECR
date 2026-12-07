-- B74:project-templates-archived ── en: fx-live-leftovers-2 AC-1 — архівні шаблони у вкладці Templates проєкту сховано за перемикачем; ru/kz — порцією нижче ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'projects.templates.showArchived',  N'en', N'Show archived templates', 1),
    (N'projects.templates.archivedBadge', N'en', N'Archived', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- B74:project-templates-archived ── кінець секції ──
-- B74:project-templates-archived ── ru/kz: ті самі ключі; en — порцією вище ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'projects.templates.showArchived',  N'ru', N'Показать архивные шаблоны'),
    (N'projects.templates.showArchived',  N'kz', N'Мұрағаттағы үлгілерді көрсету'),
    (N'projects.templates.archivedBadge', N'ru', N'В архиве'),
    (N'projects.templates.archivedBadge', N'kz', N'Мұрағатта')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- B74:project-templates-archived ── кінець секції ──
