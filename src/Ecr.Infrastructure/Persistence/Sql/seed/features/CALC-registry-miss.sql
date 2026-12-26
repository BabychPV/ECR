-- F159: the reason of #N/A names the registry and the value that was looked for.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.calcError.cause.notFoundInRegistry', N'ru', N'в справочнике «{registry}» нет записи «{value}», действующей в этом периоде (#N/A). Добавьте её или продлите срок её действия, либо исправьте значение, по которому она ищется'),
    (N'grid.calcError.cause.notFoundInRegistry', N'kz', N'«{registry}» анықтамалығында осы кезеңде қолданыстағы «{value}» жазбасы жоқ (#N/A). Оны қосыңыз немесе қолданылу мерзімін ұзартыңыз, не ол ізделетін мәнді түзетіңіз')
       ) AS v ([Key], Lang, Val)
 OPTION (RECOMPILE);
GO

INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.calcError.cause.notFoundInRegistry', N'en', N'the registry "{registry}" has no record "{value}" that is valid in this period (#N/A). Add it or extend its dates, or correct the value it is looked up by', 1)
       ) AS v ([Key], Lang, Val, Scope)
 OPTION (RECOMPILE);
GO
