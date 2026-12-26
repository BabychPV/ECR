-- CALC:approved-month-mark -- fx-approved-month-mark: a number of an approved month that would be another one today: a warning, never a formula error.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'calcStatus.approvedMonthsHint', N'en', N'Since the approval, data or a methodology version that the calculations of these months may use has changed: a value was changed or a new version was published. Calculated today, the figures could be different or the same. The approved figures stay. New ones come only after the sheet is returned to draft and recalculated. Returning needs the right to return documents, approving alone is not enough; a closed period has to be opened first.', 1),
    (N'calcStatus.approvedMonthsData', N'en', N'{months}: approved figures kept, data they may use has changed since', 1),
    (N'calcStatus.approvedMonthsVersions', N'en', N'{months}: approved figures kept, another methodology version is valid for them now', 1),
    (N'calcStatus.approvedMonthsBoth', N'en', N'{months}: approved figures kept, data and a methodology version they may use have changed since', 1),
    (N'calcStatus.approvedVersion', N'en', N'{name}: approved with version {from}; version {to}, published {date}, is valid for the month now.', 1),
    (N'calcStatus.approvedVersionFirst', N'en', N'{name}: no version was valid for the month at the approval; version {to}, published {date}, is valid now.', 1),
    (N'calcStatus.approvedVersionsMore', N'en', N'And {count} more methodologies with another version.', 1),
    (N'calcStatus.approvedMonthsNext', N'en', N'Calculated today, the figures could be different or the same. The approved figures stay. New ones come only after the sheet is returned to draft and recalculated. Returning needs the right to return documents, approving alone is not enough; a closed period has to be opened first.', 1),
    (N'grid.calcError.approved', N'en', N'This number was approved, so it stays. {source} was changed later: calculated today, the number would be different · since {when}. A new number comes only after the sheet is returned to draft and recalculated; that needs the right to return documents (approving alone is not enough), and a closed period has to be opened first.', 1),
    (N'grid.calcError.approvedHidden', N'en', N'This number was approved, so it stays. A value it depends on was changed later: calculated today, the number would be different · since {when}. A new number comes only after the sheet is returned to draft and recalculated; that needs the right to return documents (approving alone is not enough), and a closed period has to be opened first.', 1),
    (N'document.formulaErrors.approvedTitle', N'en', N'Approved numbers that would be different today', 1),
    (N'document.formulaErrors.approvedSummary', N'en', N'Cells: {count} · the approved numbers stay', 1),
    (N'document.formulaErrors.approvedBy', N'en', N'the approved number stays, {source} was changed later', 1),
    (N'document.formulaErrors.approvedHidden', N'en', N'the approved number stays, a value it depends on was changed later', 1),
    (N'document.calcIssues.approvedNumber.title', N'en', N'Approved numbers that would be different today', 1),
    (N'inspector.issues.calc.approvedNumber.problem', N'en', N'Approved numbers that would be different today', 1),
    (N'inspector.issues.calc.approvedNumber.why', N'en', N'A value they depend on was changed after the month was approved. The approved numbers stay. New ones come only after the sheet is returned to draft and recalculated; that needs the right to return documents (approving alone is not enough), and a closed period has to be opened first.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'calcStatus.approvedMonthsHint', N'ru', N'После утверждения изменились данные или версия методологии, которые могут использовать расчёты этих месяцев: изменено значение или опубликована новая версия. При расчёте сегодня показатели могли бы стать другими или остаться прежними. Утверждённые показатели остаются. Новые появятся только после возврата листа в черновик и пересчёта. Для возврата нужно право возвращать документы, одного права утверждать недостаточно; закрытый период сначала нужно открыть.'),
    (N'calcStatus.approvedMonthsHint', N'kz', N'Бекітілгеннен кейін осы айлардың есептеулері пайдалануы мүмкін деректер немесе әдістеме нұсқасы өзгерді: мән өзгертілді немесе жаңа нұсқа жарияланды. Бүгін есептелсе, көрсеткіштер басқа болуы да, сол күйінде қалуы да мүмкін. Бекітілген көрсеткіштер сақталады. Жаңалары парақ нобайға қайтарылып, қайта есептелгеннен кейін ғана шығады. Қайтару үшін құжаттарды қайтару құқығы керек, бекіту құқығы ғана жеткіліксіз; жабық кезеңді алдымен ашу керек.'),
    (N'calcStatus.approvedMonthsData', N'ru', N'{months}: утверждённые показатели сохранены, данные, которые они могут использовать, с тех пор изменились'),
    (N'calcStatus.approvedMonthsVersions', N'ru', N'{months}: утверждённые показатели сохранены, сейчас для них действует другая версия методологии'),
    (N'calcStatus.approvedMonthsBoth', N'ru', N'{months}: утверждённые показатели сохранены, данные и версия методологии, которые они могут использовать, с тех пор изменились'),
    (N'calcStatus.approvedVersion', N'ru', N'{name}: утверждено с версией {from}; сейчас для месяца действует версия {to}, опубликованная {date}.'),
    (N'calcStatus.approvedVersionFirst', N'ru', N'{name}: при утверждении для месяца не действовала ни одна версия; сейчас действует версия {to}, опубликованная {date}.'),
    (N'calcStatus.approvedVersionsMore', N'ru', N'И ещё методологий с другой версией: {count}.'),
    (N'calcStatus.approvedMonthsNext', N'ru', N'При расчёте сегодня показатели могли бы стать другими или остаться прежними. Утверждённые показатели остаются. Новые появятся только после возврата листа в черновик и пересчёта. Для возврата нужно право возвращать документы, одного права утверждать недостаточно; закрытый период сначала нужно открыть.'),
    (N'calcStatus.approvedMonthsData', N'kz', N'{months}: бекітілген көрсеткіштер сақталды, олар пайдалануы мүмкін деректер содан бері өзгерді'),
    (N'calcStatus.approvedMonthsVersions', N'kz', N'{months}: бекітілген көрсеткіштер сақталды, қазір олар үшін әдістеменің басқа нұсқасы қолданылады'),
    (N'calcStatus.approvedMonthsBoth', N'kz', N'{months}: бекітілген көрсеткіштер сақталды, олар пайдалануы мүмкін деректер мен әдістеме нұсқасы содан бері өзгерді'),
    (N'calcStatus.approvedVersion', N'kz', N'{name}: {from} нұсқасымен бекітілген; қазір ай үшін {date} жарияланған {to} нұсқасы қолданылады.'),
    (N'calcStatus.approvedVersionFirst', N'kz', N'{name}: бекіту кезінде ай үшін бірде-бір нұсқа қолданылмаған; қазір {date} жарияланған {to} нұсқасы қолданылады.'),
    (N'calcStatus.approvedVersionsMore', N'kz', N'Нұсқасы басқа тағы {count} әдістеме бар.'),
    (N'calcStatus.approvedMonthsNext', N'kz', N'Бүгін есептелсе, көрсеткіштер басқа болуы да, сол күйінде қалуы да мүмкін. Бекітілген көрсеткіштер сақталады. Жаңалары парақ нобайға қайтарылып, қайта есептелгеннен кейін ғана шығады. Қайтару үшін құжаттарды қайтару құқығы керек, бекіту құқығы ғана жеткіліксіз; жабық кезеңді алдымен ашу керек.'),
    (N'grid.calcError.approved', N'ru', N'Это число утверждено, поэтому оно остаётся. {source} изменено позже: при расчёте сегодня число было бы другим · с {when}. Новое число появится только после возврата листа в черновик и пересчёта; для этого нужно право возвращать документы (одного права утверждать недостаточно), а закрытый период сначала нужно открыть.'),
    (N'grid.calcError.approved', N'kz', N'Бұл сан бекітілген, сондықтан ол сақталады. {source} кейін өзгертілді: бүгін есептелсе, сан басқа болар еді · {when} бастап. Жаңа сан парақ нобайға қайтарылып, қайта есептелгеннен кейін ғана шығады; ол үшін құжаттарды қайтару құқығы керек (бекіту құқығы ғана жеткіліксіз), ал жабық кезеңді алдымен ашу керек.'),
    (N'grid.calcError.approvedHidden', N'ru', N'Это число утверждено, поэтому оно остаётся. Значение, от которого оно зависит, изменено позже: при расчёте сегодня число было бы другим · с {when}. Новое число появится только после возврата листа в черновик и пересчёта; для этого нужно право возвращать документы (одного права утверждать недостаточно), а закрытый период сначала нужно открыть.'),
    (N'grid.calcError.approvedHidden', N'kz', N'Бұл сан бекітілген, сондықтан ол сақталады. Ол тәуелді мән кейін өзгертілді: бүгін есептелсе, сан басқа болар еді · {when} бастап. Жаңа сан парақ нобайға қайтарылып, қайта есептелгеннен кейін ғана шығады; ол үшін құжаттарды қайтару құқығы керек (бекіту құқығы ғана жеткіліксіз), ал жабық кезеңді алдымен ашу керек.'),
    (N'document.formulaErrors.approvedTitle', N'ru', N'Утверждённые числа, которые сегодня были бы другими'),
    (N'document.formulaErrors.approvedTitle', N'kz', N'Бүгін басқаша болатын бекітілген сандар'),
    (N'document.formulaErrors.approvedSummary', N'ru', N'Ячеек: {count} · утверждённые числа остаются'),
    (N'document.formulaErrors.approvedSummary', N'kz', N'Ұяшықтар: {count} · бекітілген сандар сақталады'),
    (N'document.formulaErrors.approvedBy', N'ru', N'утверждённое число остаётся, {source} изменено позже'),
    (N'document.formulaErrors.approvedBy', N'kz', N'бекітілген сан сақталады, {source} кейін өзгертілді'),
    (N'document.formulaErrors.approvedHidden', N'ru', N'утверждённое число остаётся, значение, от которого оно зависит, изменено позже'),
    (N'document.formulaErrors.approvedHidden', N'kz', N'бекітілген сан сақталады, ол тәуелді мән кейін өзгертілді'),
    (N'document.calcIssues.approvedNumber.title', N'ru', N'Утверждённые числа, которые сегодня были бы другими'),
    (N'document.calcIssues.approvedNumber.title', N'kz', N'Бүгін басқаша болатын бекітілген сандар'),
    (N'inspector.issues.calc.approvedNumber.problem', N'ru', N'Утверждённые числа, которые сегодня были бы другими'),
    (N'inspector.issues.calc.approvedNumber.problem', N'kz', N'Бүгін басқаша болатын бекітілген сандар'),
    (N'inspector.issues.calc.approvedNumber.why', N'ru', N'Значение, от которого они зависят, изменено после утверждения месяца. Утверждённые числа остаются. Новые появятся только после возврата листа в черновик и пересчёта; для этого нужно право возвращать документы (одного права утверждать недостаточно), а закрытый период сначала нужно открыть.'),
    (N'inspector.issues.calc.approvedNumber.why', N'kz', N'Олар тәуелді мән ай бекітілгеннен кейін өзгертілді. Бекітілген сандар сақталады. Жаңалары парақ нобайға қайтарылып, қайта есептелгеннен кейін ғана шығады; ол үшін құжаттарды қайтару құқығы керек (бекіту құқығы ғана жеткіліксіз), ал жабық кезеңді алдымен ашу керек.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'calcStatus.approvedMonths', N'en', N'{months}: approved — figures are never recalculated', N'{months}: approved figures kept, data or a methodology version they may use has changed since'),
    (N'calcStatus.approvedMonths', N'ru', N'{months}: утверждены — показатели не пересчитываются', N'{months}: утверждённые показатели сохранены, данные или версия методологии, которые они могут использовать, с тех пор изменились'),
    (N'calcStatus.approvedMonths', N'kz', N'{months}: бекітілген — көрсеткіштер қайта есептелмейді', N'{months}: бекітілген көрсеткіштер сақталды, олар пайдалануы мүмкін деректер немесе әдістеме нұсқасы содан бері өзгерді'),
    (N'calcStatus.approvedMonths', N'en', N'{months}: approved figures kept, data they may use was changed later', N'{months}: approved figures kept, data or a methodology version they may use has changed since'),
    (N'calcStatus.approvedMonths', N'ru', N'{months}: утверждённые показатели сохранены, данные, которые они могут использовать, изменены позже', N'{months}: утверждённые показатели сохранены, данные или версия методологии, которые они могут использовать, с тех пор изменились'),
    (N'calcStatus.approvedMonths', N'kz', N'{months}: бекітілген көрсеткіштер сақталды, олар пайдалануы мүмкін деректер кейін өзгертілді', N'{months}: бекітілген көрсеткіштер сақталды, олар пайдалануы мүмкін деректер немесе әдістеме нұсқасы содан бері өзгерді'),
    (N'calcStatus.approvedMonthsHint', N'en', N'Data that the calculations of these months may use was changed after the approval. The approved figures stay. New ones come only after the sheet is returned to draft and recalculated. Returning needs the right to return documents, approving alone is not enough; a closed period has to be opened first.', N'Since the approval, data or a methodology version that the calculations of these months may use has changed: a value was changed or a new version was published. Calculated today, the figures could be different or the same. The approved figures stay. New ones come only after the sheet is returned to draft and recalculated. Returning needs the right to return documents, approving alone is not enough; a closed period has to be opened first.'),
    (N'calcStatus.approvedMonthsHint', N'ru', N'Данные, которые могут использовать расчёты этих месяцев, изменены после утверждения. Утверждённые показатели остаются. Новые появятся только после возврата листа в черновик и пересчёта. Для возврата нужно право возвращать документы, одного права утверждать недостаточно; закрытый период сначала нужно открыть.', N'После утверждения изменились данные или версия методологии, которые могут использовать расчёты этих месяцев: изменено значение или опубликована новая версия. При расчёте сегодня показатели могли бы стать другими или остаться прежними. Утверждённые показатели остаются. Новые появятся только после возврата листа в черновик и пересчёта. Для возврата нужно право возвращать документы, одного права утверждать недостаточно; закрытый период сначала нужно открыть.'),
    (N'calcStatus.approvedMonthsHint', N'kz', N'Осы айлардың есептеулері пайдалануы мүмкін деректер бекітілгеннен кейін өзгертілді. Бекітілген көрсеткіштер сақталады. Жаңалары парақ нобайға қайтарылып, қайта есептелгеннен кейін ғана шығады. Қайтару үшін құжаттарды қайтару құқығы керек, бекіту құқығы ғана жеткіліксіз; жабық кезеңді алдымен ашу керек.', N'Бекітілгеннен кейін осы айлардың есептеулері пайдалануы мүмкін деректер немесе әдістеме нұсқасы өзгерді: мән өзгертілді немесе жаңа нұсқа жарияланды. Бүгін есептелсе, көрсеткіштер басқа болуы да, сол күйінде қалуы да мүмкін. Бекітілген көрсеткіштер сақталады. Жаңалары парақ нобайға қайтарылып, қайта есептелгеннен кейін ғана шығады. Қайтару үшін құжаттарды қайтару құқығы керек, бекіту құқығы ғана жеткіліксіз; жабық кезеңді алдымен ашу керек.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
