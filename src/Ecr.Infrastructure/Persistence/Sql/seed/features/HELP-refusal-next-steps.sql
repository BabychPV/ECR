-- HELP:refusal-next-steps -- ru/kz: fx-user-help-2212 -- a refusal says what, why and what to do next --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-ROW-0409.sharedValueOfApprovedMonths', N'ru', N'Строку нельзя удалить: её общие значения показывают утверждённые месяцы ({months}). Сначала верните эти месяцы на редактирование.'),
    (N'err.ECR-ROW-0409.sharedValueOfApprovedMonths', N'kz', N'Бұл жолды жоюға болмайды: оның ортақ мәндерін бекітілген айлар ({months}) көрсетеді. Алдымен сол айларды өңдеуге қайтарыңыз.'),
    (N'permits.sheetBinding.warning.approvedMonthsNamed', N'ru', N'Не обновлено ячеек: {count}. Их показывают утверждённые месяцы ({months}). Чтобы обновить их, верните эти месяцы на редактирование.'),
    (N'permits.sheetBinding.warning.approvedMonthsNamed', N'kz', N'Жаңартылмаған ұяшықтар: {count}. Оларды бекітілген айлар ({months}) көрсетеді. Жаңарту үшін сол айларды өңдеуге қайтарыңыз.'),
    (N'err.ECR-CALC-0422.recalcTooLarge', N'ru', N'В одном шаге пересчёта больше {max} вычисляемых ячеек, поэтому шаг не записан, его прежние числа остались. Попросите администратора увеличить настройку Recalculation:PendingFormulaMaxCells.'),
    (N'err.ECR-CALC-0422.recalcTooLarge', N'kz', N'Қайта есептеудің бір қадамында {max} мәннен көп есептелетін ұяшық бар, сондықтан қадам жазылмады, оның бұрынғы сандары қалды. Әкімшіден Recalculation:PendingFormulaMaxCells баптауын арттыруды сұраңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO

-- HELP:refusal-next-steps -- en --
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-ROW-0409.sharedValueOfApprovedMonths', N'en', N'This row cannot be deleted: approved months ({months}) show its shared values. Return those months for editing first.', 1),
    (N'permits.sheetBinding.warning.approvedMonthsNamed', N'en', N'Cells not updated: {count}. Approved months ({months}) show them. To update them, return those months for editing.', 1),
    (N'err.ECR-CALC-0422.recalcTooLarge', N'en', N'The recalculation has more than {max} calculated cells in one step, so the step was not written and its previous numbers stay. Ask the administrator to raise the setting Recalculation:PendingFormulaMaxCells.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

-- HELP:refusal-next-steps -- changed texts of the flaring screen (keys of CALCSUBJ-outdated.sql and CALCSUBJ-rejected-rows.sql) --
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'flaring.outsideOutdatedHint', N'en',
     N'{period} belongs to no linked project, and its data or methodology changed, or its last run failed. The numbers shown are out of date and are not recalculated. The owner decides about this month.',
     N'{period} belongs to no linked project, and its data or methodology changed, or its last run failed. The numbers shown are out of date and are not recalculated. To calculate it again, link a project whose dates cover it in the calculation settings.'),
    (N'flaring.outsideOutdatedHint', N'ru',
     N'{period} не относится ни к одному связанному проекту, а его данные или методология изменились, или последний расчёт не удался. Показанные числа устарели и не пересчитываются. Решение об этом месяце принимает владелец.',
     N'{period} не относится ни к одному связанному проекту, а его данные или методология изменились, или последний расчёт не удался. Показанные числа устарели и не пересчитываются. Чтобы рассчитать месяц заново, свяжите в настройках расчёта проект, даты которого его охватывают.'),
    (N'flaring.outsideOutdatedHint', N'kz',
     N'{period} байланыстырылған жобалардың ешқайсысына жатпайды, ал оның деректері немесе әдістемесі өзгерген, не соңғы есеп сәтсіз аяқталған. Көрсетілген сандар ескірген және қайта есептелмейді. Бұл ай туралы шешімді иесі қабылдайды.',
     N'{period} байланыстырылған жобалардың ешқайсысына жатпайды, ал оның деректері немесе әдістемесі өзгерген, не соңғы есеп сәтсіз аяқталған. Көрсетілген сандар ескірген және қайта есептелмейді. Айды қайта есептеу үшін есеп баптауларында күндері оны қамтитын жобаны байланыстырыңыз.'),
    (N'flaring.outsideRecalculate', N'en',
     N'The month belongs to no linked project and is not calculated',
     N'The month belongs to no linked project and is not calculated. Link a project whose dates cover it first.'),
    (N'flaring.outsideRecalculate', N'ru',
     N'Месяц не относится ни к одному связанному проекту и не рассчитывается',
     N'Месяц не относится ни к одному связанному проекту и не рассчитывается. Сначала свяжите проект, даты которого его охватывают.'),
    (N'flaring.outsideRecalculate', N'kz',
     N'Ай байланыстырылған жобалардың ешқайсысына жатпайды және есептелмейді',
     N'Ай байланыстырылған жобалардың ешқайсысына жатпайды және есептелмейді. Алдымен күндері оны қамтитын жобаны байланыстырыңыз.'),
    (N'flaring.outsideApprove', N'en',
     N'The numbers are out of date: the month belongs to no linked project. They cannot be approved.',
     N'The numbers are out of date: the month belongs to no linked project. They cannot be approved. Link a project whose dates cover it first.'),
    (N'flaring.outsideApprove', N'ru',
     N'Числа устарели: месяц не относится ни к одному связанному проекту. Утвердить их нельзя.',
     N'Числа устарели: месяц не относится ни к одному связанному проекту. Утвердить их нельзя. Сначала свяжите проект, даты которого его охватывают.'),
    (N'flaring.outsideApprove', N'kz',
     N'Сандар ескірген: ай байланыстырылған жобалардың ешқайсысына жатпайды. Оларды бекітуге болмайды.',
     N'Сандар ескірген: ай байланыстырылған жобалардың ешқайсысына жатпайды. Оларды бекітуге болмайды. Алдымен күндері оны қамтитын жобаны байланыстырыңыз.'),
    (N'err.ECR-CALC-0409.calcSubjectApproveOutsideProjects', N'en',
     N'Period {periodKey} of calculation {code} cannot be approved: it belongs to no linked project and its numbers are out of date.',
     N'Period {periodKey} of calculation {code} cannot be approved: it belongs to no linked project and its numbers are out of date. Link a project whose dates cover it first.'),
    (N'err.ECR-CALC-0409.calcSubjectApproveOutsideProjects', N'ru',
     N'Период {periodKey} расчёта {code} нельзя утвердить: он не относится ни к одному связанному проекту, и его числа устарели.',
     N'Период {periodKey} расчёта {code} нельзя утвердить: он не относится ни к одному связанному проекту, и его числа устарели. Сначала свяжите проект, даты которого его охватывают.'),
    (N'err.ECR-CALC-0409.calcSubjectApproveOutsideProjects', N'kz',
     N'{code} есебінің {periodKey} кезеңін бекітуге болмайды: ол байланыстырылған жобалардың ешқайсысына жатпайды және сандары ескірген.',
     N'{code} есебінің {periodKey} кезеңін бекітуге болмайды: ол байланыстырылған жобалардың ешқайсысына жатпайды және сандары ескірген. Алдымен күндері оны қамтитын жобаны байланыстырыңыз.'),
    (N'flaring.rejectedShown', N'en',
     N'The first {shown} of {total} are shown.',
     N'The first {shown} of {total} are shown. Fix the causes shown and recalculate the month to see the rest.'),
    (N'flaring.rejectedShown', N'ru',
     N'Показаны первые {shown} из {total}.',
     N'Показаны первые {shown} из {total}. Чтобы увидеть остальные, устраните показанные причины и пересчитайте месяц.'),
    (N'flaring.rejectedShown', N'kz',
     N'{total} жолдың алғашқы {shown} жолы көрсетілген.',
     N'{total} жолдың алғашқы {shown} жолы көрсетілген. Қалғанын көру үшін көрсетілген себептерді жойып, айды қайта есептеңіз.'),
    (N'flaring.rejected.sourceMissing', N'en',
     N'No data in the source document «{source}» for {period}.',
     N'No data in the source document «{source}» for {period}. Fill it in and recalculate the month.'),
    (N'flaring.rejected.sourceMissing', N'ru',
     N'Нет данных документа-источника «{source}» за {period}.',
     N'Нет данных документа-источника «{source}» за {period}. Заполните его и пересчитайте месяц.'),
    (N'flaring.rejected.sourceMissing', N'kz',
     N'{period} кезеңіне «{source}» дереккөз құжатының деректері жоқ.',
     N'{period} кезеңіне «{source}» дереккөз құжатының деректері жоқ. Оны толтырып, айды қайта есептеңіз.'),
    (N'flaring.rejected.rule', N'en',
     N'Rejected by the calculation rules: {rule}',
     N'Rejected by the calculation rules: {rule}. Correct the row in the source or the rule, then recalculate.'),
    (N'flaring.rejected.rule', N'ru',
     N'Отклонено правилами расчёта: {rule}',
     N'Отклонено правилами расчёта: {rule}. Исправьте строку в источнике или само правило и пересчитайте.'),
    (N'flaring.rejected.rule', N'kz',
     N'Есеп ережелері қабылдамады: {rule}',
     N'Есеп ережелері қабылдамады: {rule}. Дереккөздегі жолды немесе ереженің өзін түзетіп, қайта есептеңіз.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
