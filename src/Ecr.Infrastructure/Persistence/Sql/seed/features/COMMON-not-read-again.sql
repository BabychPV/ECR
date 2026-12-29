-- A new reading failed and the former answer stays on the screen (shared/ui/NotReadAgain.tsx, F322). {time} - when it was read.
-- ⚠ kz: a working translation, for the terminologist to check.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'common.notReadAgain', N'ru', N'Не удалось прочитать заново. Показаны данные на {time}, с тех пор они могли измениться.'),
    (N'common.notReadAgain', N'kz', N'Қайта оқу мүмкін болмады. Деректер {time} жағдайы бойынша көрсетілген, содан бері өзгерген болуы мүмкін.'),
    (N'health.stateAsOf', N'ru', N'{state} (на {time})'),
    (N'health.stateAsOf', N'kz', N'{state} ({time} бойынша)')
       ) AS v ([Key], Lang, Val)
 OPTION (RECOMPILE);
GO

INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'common.notReadAgain', N'en', N'This could not be read again. Shown as of {time}; it may have changed since.', 1),
    (N'health.stateAsOf', N'en', N'{state} as of {time}', 1)
       ) AS v ([Key], Lang, Val, Scope)
 OPTION (RECOMPILE);
GO
