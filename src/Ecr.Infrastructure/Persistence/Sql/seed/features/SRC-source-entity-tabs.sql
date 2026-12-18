-- SRC:entity-tabs ── сторінка сутності джерела: «Події» лише де є зіставлення з документом; «Читання» → «Дані PI» ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'sources.entityPage.openPiData', N'en', N'View read data in PI data', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'sources.entityPage.openPiData', N'ru', N'Посмотреть прочитанные данные в «Данных из PI»'),
    (N'sources.entityPage.openPiData', N'kz', N'Оқылған деректерді «PI деректері» бөлімінде қарау')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- SRC:entity-tabs ── кінець секції ──
