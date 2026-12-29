-- B80:source-month-not-approved ── ru/kz: B80 N2b (R3.1 A3), подання й затвердження Land за місяць, якого джерело HSE400 ще не затвердило; власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-SUB-4221.sourceMonthNotApproved', N'ru', N'Лист нельзя подать или утвердить: период {sourcePeriodKey} документа-источника ({sourceProjectCode}) ещё не утверждён. Сначала утвердите этот период документа-источника.'),
    (N'err.ECR-SUB-4221.sourceMonthNotApproved', N'kz', N'Парақты тапсыруға немесе бекітуге болмайды: бастапқы құжаттың ({sourceProjectCode}) {sourcePeriodKey} кезеңі әлі бекітілмеген. Алдымен бастапқы құжаттың осы кезеңін бекітіңіз.'),
    (N'err.ECR-SUB-4221.sourceMonthNotApprovedHidden', N'ru', N'Лист нельзя подать или утвердить: период {sourcePeriodKey} документа-источника ещё не утверждён. У вас нет доступа к документу-источнику. Обратитесь к администратору проекта, в котором находится ваш документ: он узнает, какой это документ-источник и кто утверждает его период.'),
    (N'err.ECR-SUB-4221.sourceMonthNotApprovedHidden', N'kz', N'Парақты тапсыруға немесе бекітуге болмайды: бастапқы құжаттың {sourcePeriodKey} кезеңі әлі бекітілмеген. Сізде бастапқы құжатқа қолжетімділік жоқ. Өз құжатыңыз орналасқан жобаның әкімшісіне хабарласыңыз: ол қай құжат бастапқы екенін және оның кезеңін кім бекітетінін анықтайды.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- B80:source-month-not-approved ── кінець секції ──

-- B80:source-month-not-approved ── en: відмова подання й затвердження споживача зв'язки ApprovedOnly (SourceMonthApprovalCheck); ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-SUB-4221.sourceMonthNotApproved', N'en', N'The sheet cannot be submitted or approved: period {sourcePeriodKey} of the source document ({sourceProjectCode}) is not approved yet. Approve that period of the source document first.', 1),
    (N'err.ECR-SUB-4221.sourceMonthNotApprovedHidden', N'en', N'The sheet cannot be submitted or approved: period {sourcePeriodKey} of the source document is not approved yet. You have no access to the source document. Ask the administrator of the project your document is in: they can find out which source document it is and who approves its period.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- B80:source-month-not-approved ── кінець секції ──

-- J17 -- the word "period": a project has months, quarters or years.
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'err.ECR-SUB-4221.sourceMonthNotApproved', N'ru', N'Лист нельзя подать или утвердить: месяц {sourcePeriodKey} документа-источника ({sourceProjectCode}) ещё не утверждён. Сначала утвердите этот месяц документа-источника.',
     N'Лист нельзя подать или утвердить: период {sourcePeriodKey} документа-источника ({sourceProjectCode}) ещё не утверждён. Сначала утвердите этот период документа-источника.'),
    (N'err.ECR-SUB-4221.sourceMonthNotApproved', N'kz', N'Парақты тапсыруға немесе бекітуге болмайды: бастапқы құжаттың ({sourceProjectCode}) {sourcePeriodKey} айы әлі бекітілмеген. Алдымен бастапқы құжаттың осы айын бекітіңіз.',
     N'Парақты тапсыруға немесе бекітуге болмайды: бастапқы құжаттың ({sourceProjectCode}) {sourcePeriodKey} кезеңі әлі бекітілмеген. Алдымен бастапқы құжаттың осы кезеңін бекітіңіз.'),
    (N'err.ECR-SUB-4221.sourceMonthNotApprovedHidden', N'ru', N'Лист нельзя подать или утвердить: месяц {sourcePeriodKey} документа-источника ещё не утверждён. У вас нет доступа к документу-источнику. Обратитесь к администратору проекта, в котором находится ваш документ: он узнает, какой это документ-источник и кто утверждает его месяц.',
     N'Лист нельзя подать или утвердить: период {sourcePeriodKey} документа-источника ещё не утверждён. У вас нет доступа к документу-источнику. Обратитесь к администратору проекта, в котором находится ваш документ: он узнает, какой это документ-источник и кто утверждает его период.'),
    (N'err.ECR-SUB-4221.sourceMonthNotApprovedHidden', N'kz', N'Парақты тапсыруға немесе бекітуге болмайды: бастапқы құжаттың {sourcePeriodKey} айы әлі бекітілмеген. Сізде бастапқы құжатқа қолжетімділік жоқ. Өз құжатыңыз орналасқан жобаның әкімшісіне хабарласыңыз: ол қай құжат бастапқы екенін және оның айын кім бекітетінін анықтайды.',
     N'Парақты тапсыруға немесе бекітуге болмайды: бастапқы құжаттың {sourcePeriodKey} кезеңі әлі бекітілмеген. Сізде бастапқы құжатқа қолжетімділік жоқ. Өз құжатыңыз орналасқан жобаның әкімшісіне хабарласыңыз: ол қай құжат бастапқы екенін және оның кезеңін кім бекітетінін анықтайды.'),
    (N'err.ECR-SUB-4221.sourceMonthNotApproved', N'en', N'The sheet cannot be submitted or approved: month {sourcePeriodKey} of the source document ({sourceProjectCode}) is not approved yet. Approve that month of the source document first.',
     N'The sheet cannot be submitted or approved: period {sourcePeriodKey} of the source document ({sourceProjectCode}) is not approved yet. Approve that period of the source document first.'),
    (N'err.ECR-SUB-4221.sourceMonthNotApprovedHidden', N'en', N'The sheet cannot be submitted or approved: month {sourcePeriodKey} of the source document is not approved yet. You have no access to the source document. Ask the administrator of the project your document is in: they can find out which source document it is and who approves its month.',
     N'The sheet cannot be submitted or approved: period {sourcePeriodKey} of the source document is not approved yet. You have no access to the source document. Ask the administrator of the project your document is in: they can find out which source document it is and who approves its period.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
