-- HSE400:empty-month ── ru/kz: land-gas-silent-zero — у HSE400 за місяць введено лише нулі, складу газу немає, Land рахує 0 без даних; власна порція ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'document.calcIssues.source.emptyMonth.title', N'ru', N'Нет состава газа и теплоты сгорания за {months}: в HSE400 введены только нули — результаты этих месяцев недостоверны'),
    (N'document.calcIssues.source.emptyMonth.title', N'kz', N'{months} үшін газ құрамы мен жану жылуы жоқ: HSE400-де тек нөлдер енгізілген — бұл айлардың нәтижелері сенімсіз'),
    (N'inspector.issues.calc.sourceEmptyMonth.problem', N'ru', N'Нет состава газа и теплоты сгорания за {months}'),
    (N'inspector.issues.calc.sourceEmptyMonth.problem', N'kz', N'{months} үшін газ құрамы мен жану жылуы жоқ'),
    (N'inspector.issues.calc.sourceEmptyMonth.why', N'ru', N'В HSE400 за этот месяц введены только нули, поэтому выбросы от газа равны нулю или неверны. Попросите владельца HSE400 ввести состав газа.'),
    (N'inspector.issues.calc.sourceEmptyMonth.why', N'kz', N'HSE400-де бұл ай үшін тек нөлдер енгізілген, сондықтан газдан шығатын шығарындылар нөлге тең немесе қате. HSE400 иесінен газ құрамын енгізуді сұраңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- HSE400:empty-month ── кінець секції ──

-- HSE400:empty-month ── en: та сама порція англійською (ru/kz — вище) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'document.calcIssues.source.emptyMonth.title', N'en', N'No gas composition or lower heating value for {months}: HSE400 has only zeros — the results of these months are not reliable', 1),
    (N'inspector.issues.calc.sourceEmptyMonth.problem', N'en', N'No gas composition or lower heating value for {months}', 1),
    (N'inspector.issues.calc.sourceEmptyMonth.why', N'en', N'HSE400 has only zeros for this month, so gas emissions are zero or wrong. Ask the HSE400 owner to enter the gas composition.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- HSE400:empty-month ── кінець секції ──
