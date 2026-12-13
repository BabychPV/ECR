-- CALCSUBJ:stream-one-object ── ru/kz: «один потік — один об'єкт» при записі прив'язок потоку (project-window, етап 4, §7.3); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-CALC-0409.calcSubjectStreamProjectOverlap', N'ru', N'Поток нельзя привязать к проектам {projectA} и {projectB}: их даты пересекаются. Один поток относится к одному объекту — оставьте проекты с непересекающимися датами.'),
    (N'err.ECR-CALC-0409.calcSubjectStreamProjectOverlap', N'kz', N'Ағынды {projectA} және {projectB} жобаларына байланыстыруға болмайды: олардың күндері қиылысады. Бір ағын бір нысанға жатады — күндері қиылыспайтын жобаларды қалдырыңыз.'),
    (N'err.ECR-CALC-0409.calcSubjectStreamProjectTimeZone', N'ru', N'Поток нельзя привязать к проектам {projectA} и {projectB}: они в разных часовых поясах. Все проекты одного потока должны быть в одном часовом поясе.'),
    (N'err.ECR-CALC-0409.calcSubjectStreamProjectTimeZone', N'kz', N'Ағынды {projectA} және {projectB} жобаларына байланыстыруға болмайды: олар әртүрлі уақыт белдеулерінде. Бір ағынның барлық жобалары бір уақыт белдеуінде болуы керек.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:stream-one-object ── кінець секції ──
-- CALCSUBJ:stream-one-object ── en: «один потік — один об'єкт» при записі прив'язок потоку; ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-CALC-0409.calcSubjectStreamProjectOverlap', N'en', N'The stream cannot be linked to projects {projectA} and {projectB}: their dates overlap. One stream belongs to one facility — keep projects whose dates do not overlap.', 1),
    (N'err.ECR-CALC-0409.calcSubjectStreamProjectTimeZone', N'en', N'The stream cannot be linked to projects {projectA} and {projectB}: they are in different time zones. All projects of one stream must be in the same time zone.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:stream-one-object ── кінець секції ──
