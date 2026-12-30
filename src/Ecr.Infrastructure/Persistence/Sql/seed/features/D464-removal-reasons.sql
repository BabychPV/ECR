-- F373: the other reasons why a removal of missing events is asked again, and that some mappings are asked about later.
-- kz - a working translation, for the terminologist to check.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'sourceEvents.removalWithoutRows', N'ru', N'В подтверждении не указано, какие именно события удалить, поэтому его нужно дать ещё раз.'),
    (N'sourceEvents.removalWithoutRows', N'kz', N'Растауда нақты қай оқиғаларды жою керегі көрсетілмеген, сондықтан оны қайта беру керек.'),
    (N'sourceEvents.removalNotConfirmed', N'ru', N'Подтверждение относилось не ко всем сопоставлениям, остальные нужно подтвердить отдельно.'),
    (N'sourceEvents.removalNotConfirmed', N'kz', N'Растау барлық салыстыруға қатысты болмады, қалғандарын бөлек растау керек.'),
    (N'sourceEvents.removalMore', N'ru', N'И ещё сопоставлений: {count}. О них система спросит после этих.'),
    (N'sourceEvents.removalMore', N'kz', N'Тағы салыстырулар: {count}. Жүйе олар туралы осылардан кейін сұрайды.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'sourceEvents.removalWithoutRows', N'en', N'The confirmation did not say which events to remove, so it has to be given again.', 1),
    (N'sourceEvents.removalNotConfirmed', N'en', N'The confirmation did not cover all mappings; the others have to be confirmed separately.', 1),
    (N'sourceEvents.removalMore', N'en', N'And more mappings: {count}. You will be asked about them after these.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
