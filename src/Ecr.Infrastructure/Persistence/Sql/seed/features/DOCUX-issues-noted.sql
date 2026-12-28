-- DOCUX:issues-noted -- the heading over the lines of the Issues panel that no number counts, and the line of the submit and approve dialogs (D-616) --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'inspector.issues.noted', N'ru', N'К сведению, в число не входит'),
    (N'inspector.issues.noted', N'kz', N'Мәлімет үшін, санға кірмейді'),
    (N'workflow.confirmSourceChanged', N'ru', N'Данные источника за {periods} изменились после утверждения: утверждённые числа могли устареть. Продолжить можно; сначала посмотрите замечания.'),
    (N'workflow.confirmSourceChanged', N'kz', N'{periods} бойынша дереккөз деректері бекітілгеннен кейін өзгерді: бекітілген сандар ескірген болуы мүмкін. Жалғастыруға болады; алдымен ескертулерді қараңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO

INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'inspector.issues.noted', N'en', N'For your information, not counted', 1),
    (N'workflow.confirmSourceChanged', N'en', N'The source data for {periods} changed after approval: the approved numbers may be outdated. You can continue; check Issues first.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
