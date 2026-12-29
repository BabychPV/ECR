-- UI:usage-closed -- ru/kz: "Where used" of an entry and of a permit says that what is closed to the reader is not counted --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'usage.closedNotCounted', N'ru', N'Документы, листы и столбцы, закрытые для вас, если такие есть, здесь не учитываются. Пустой список не доказывает, что использования нет.'),
    (N'usage.closedNotCounted', N'kz', N'Сізге жабық құжаттар, парақтар және бағандар болса, олар мұнда есептелмейді. Бос тізім еш жерде қолданылмайтынын дәлелдемейді.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO

-- UI:usage-closed -- en --
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'usage.closedNotCounted', N'en', N'Documents, sheets and columns that are closed to you, if any, are not counted here. An empty list does not prove that nothing uses it.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
