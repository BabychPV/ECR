-- DOCUX:issues-counters ── fx-issues-counters-1215: один підрахунок Issues з названою областю (тост, «!» шапки, порожній аркуш); ru/kz ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'document.validation.summaryErrors', N'ru', N'Проверка завершена. В документе ошибок: {errors}, предупреждений: {warnings}; на листе «{sheet}» — ошибок: {sheetErrors}, предупреждений: {sheetWarnings}.'),
    (N'document.validation.summaryErrors', N'kz', N'Тексеру аяқталды. Құжатта қателер: {errors}, ескертулер: {warnings}; «{sheet}» парағында — қателер: {sheetErrors}, ескертулер: {sheetWarnings}.'),
    (N'document.validation.summaryWarnings', N'ru', N'Проверка завершена. Ошибок нет; в документе предупреждений: {warnings}, на листе «{sheet}» — {sheetWarnings}.'),
    (N'document.validation.summaryWarnings', N'kz', N'Тексеру аяқталды. Қате жоқ; құжатта ескертулер: {warnings}, «{sheet}» парағында — {sheetWarnings}.'),
    (N'document.issueErrors.chip', N'ru', N'Ошибок в документе: {count}'),
    (N'document.issueErrors.chip', N'kz', N'Құжаттағы қателер: {count}'),
    (N'document.issueErrors.unknown', N'ru', N'Есть ошибки'),
    (N'document.issueErrors.unknown', N'kz', N'Қателер бар'),
    (N'document.issueErrors.hint', N'ru', N'Документ: ошибок {errors}, предупреждений {warnings}. Этот лист: ошибок {sheetErrors}, предупреждений {sheetWarnings}. Нажмите, чтобы открыть «Замечания».'),
    (N'document.issueErrors.hint', N'kz', N'Құжат: қателер {errors}, ескертулер {warnings}. Осы парақ: қателер {sheetErrors}, ескертулер {sheetWarnings}. «Ескертпелерді» ашу үшін басыңыз.'),
    (N'document.issueErrors.unknownHint', N'ru', N'В таблицах документа есть ошибки проверки. Нажмите, чтобы открыть «Замечания».'),
    (N'document.issueErrors.unknownHint', N'kz', N'Құжат кестелерінде тексеру қателері бар. «Ескертпелерді» ашу үшін басыңыз.'),
    (N'inspector.issues.sheetLocked', N'ru', N'Период {period} этого листа подан или утверждён: пустые ячейки здесь не считаются замечаниями.'),
    (N'inspector.issues.sheetLocked', N'kz', N'Осы парақтың {period} кезеңі тапсырылды немесе бекітілді: мұндағы бос ұяшықтар ескерту ретінде саналмайды.'),
    (N'inspector.issues.documentStill', N'ru', N'В документе остаются ошибок: {errors}, предупреждений: {warnings}.'),
    (N'inspector.issues.documentStill', N'kz', N'Құжатта қалды — қателер: {errors}, ескертулер: {warnings}.'),
    (N'inspector.issues.showDocument', N'ru', N'Показать весь документ'),
    (N'inspector.issues.showDocument', N'kz', N'Бүкіл құжатты көрсету')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'document.validation.summaryErrors', N'en', N'Validation done. Document: {errors} error(s), {warnings} warning(s); sheet «{sheet}»: {sheetErrors} error(s), {sheetWarnings} warning(s).', 1),
    (N'document.validation.summaryWarnings', N'en', N'Validation done. No errors; document: {warnings} warning(s), sheet «{sheet}»: {sheetWarnings}.', 1),
    (N'document.issueErrors.chip', N'en', N'{count} error(s) in document', 1),
    (N'document.issueErrors.unknown', N'en', N'Errors found', 1),
    (N'document.issueErrors.hint', N'en', N'Document: {errors} error(s), {warnings} warning(s). This sheet: {sheetErrors} error(s), {sheetWarnings} warning(s). Click to open Issues.', 1),
    (N'document.issueErrors.unknownHint', N'en', N'Document tables have validation errors. Click to open Issues.', 1),
    (N'inspector.issues.sheetLocked', N'en', N'{period} is submitted or approved for this sheet: empty cells here are not counted as issues.', 1),
    (N'inspector.issues.documentStill', N'en', N'The document still has {errors} error(s) and {warnings} warning(s).', 1),
    (N'inspector.issues.showDocument', N'en', N'Show whole document', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- DOCUX:issues-counters ── кінець секції ──

-- DOCUX:issues-counters ── прибрані ключі: тост «Data rules: no errors. Issues still lists N error(s)» змішував області; замінено на document.validation.summary* ──
INSERT INTO #UiRemoved ([Key], Lang, OldVal)
SELECT v.[Key], v.Lang, v.OldVal
  FROM (VALUES
    (N'document.validation.issuesErrors', N'en', N'Data rules: no errors. Issues still lists {count} error(s) (calculation, required cells) — open Issues.'),
    (N'document.validation.issuesErrors', N'ru', N'Правила данных: ошибок нет. В «Замечаниях» остаётся ошибок: {count} (расчёт, обязательные ячейки) — откройте «Замечания».'),
    (N'document.validation.issuesErrors', N'kz', N'Деректер ережелері: қате жоқ. «Ескертпелерде» қателер қалды: {count} (есептеу, міндетті ұяшықтар) — «Ескертпелерді» ашыңыз.'),
    (N'document.validation.issuesWarnings', N'en', N'Data rules: no errors. Issues still lists {count} warning(s).'),
    (N'document.validation.issuesWarnings', N'ru', N'Правила данных: ошибок нет. В «Замечаниях» остаётся предупреждений: {count}.'),
    (N'document.validation.issuesWarnings', N'kz', N'Деректер ережелері: қате жоқ. «Ескертпелерде» ескертулер қалды: {count}.'),
    (N'document.validation.errorsIssues', N'en', N'Validation found {count} error(s). Issues also lists {issues} more item(s) (calculation, required cells).'),
    (N'document.validation.errorsIssues', N'ru', N'Проверка нашла ошибок: {count}. Кроме них в «Замечаниях» ещё пунктов: {issues} (расчёт, обязательные ячейки).'),
    (N'document.validation.errorsIssues', N'kz', N'Тексеру {count} қате тапты. Одан бөлек «Ескертпелерде» тағы {issues} тармақ бар (есептеу, міндетті ұяшықтар).')
       ) AS v ([Key], Lang, OldVal)
OPTION (RECOMPILE);
GO
-- DOCUX:issues-counters ── кінець секції ──
