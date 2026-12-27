-- HSE400:empty-month ── ru/kz: land-gas-silent-zero — у HSE400 за місяць введено лише нулі, складу газу немає, Land рахує 0 без даних; власна порція ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'document.calcIssues.source.emptyMonth.title', N'ru', N'Нет исходных данных за {months}: в документе-источнике введены только нули — результаты этих периодов недостоверны'),
    (N'document.calcIssues.source.emptyMonth.title', N'kz', N'{months} үшін бастапқы деректер жоқ: бастапқы құжатта тек нөлдер енгізілген — бұл кезеңдердің нәтижелері сенімсіз'),
    (N'inspector.issues.calc.sourceEmptyMonth.problem', N'ru', N'Нет состава газа и теплоты сгорания за {months}'),
    (N'inspector.issues.calc.sourceEmptyMonth.problem', N'kz', N'{months} үшін газ құрамы мен жану жылуы жоқ'),
    (N'inspector.issues.calc.sourceEmptyMonth.why', N'ru', N'В документе-источнике за этот период введены только нули, поэтому результаты по нему равны нулю или неверны. Попросите владельца документа-источника ввести данные.'),
    (N'inspector.issues.calc.sourceEmptyMonth.why', N'kz', N'Бастапқы құжатта бұл кезең үшін тек нөлдер енгізілген, сондықтан оған негізделген нәтижелер нөлге тең немесе қате. Бастапқы құжаттың иесінен деректерді енгізуді сұраңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- HSE400:empty-month ── кінець секції ──

-- HSE400:empty-month ── en: та сама порція англійською (ru/kz — вище) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'document.calcIssues.source.emptyMonth.title', N'en', N'No source data for {months}: the source document has only zeros — the results of these periods are not reliable', 1),
    (N'inspector.issues.calc.sourceEmptyMonth.problem', N'en', N'No gas composition or lower heating value for {months}', 1),
    (N'inspector.issues.calc.sourceEmptyMonth.why', N'en', N'The source document has only zeros for this period, so the results that use it are zero or wrong. Ask the owner of the source document to enter the data.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- HSE400:empty-month ── кінець секції ──
