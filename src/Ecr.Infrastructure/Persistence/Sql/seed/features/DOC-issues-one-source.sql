-- DOC-issues-one-source ── ru/kz: Issues — збережена перевірка застаріла відносно живої свіжості (P-1204-ISSUES-ONE-SOURCE) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'issues.validationOutdated', N'ru', N'После этой проверки изменились данные или результаты расчёта ({changedAt}); замечания могут быть устаревшими — запустите проверку снова.'),
    (N'issues.validationOutdated', N'kz', N'Осы тексеруден кейін деректер немесе есептеу нәтижелері өзгерді ({changedAt}); ескертулер ескірген болуы мүмкін — тексеруді қайта іске қосыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- DOC-issues-one-source ── кінець секції ──
-- DOC-issues-one-source ── en: Issues — stored check is out of date ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'issues.validationOutdated', N'en', N'The data or calculation results changed after this check ({changedAt}); the findings may be out of date — run the check again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- DOC-issues-one-source ── кінець секції ──
