-- DOC-header-redesign ── ru/kz: шапка документа за макетом v5 (місяць і стан, смужка 12 місяців, «Next step»); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'document.strip.label', N'ru', N'Месяцы {year}'),
    (N'document.strip.label', N'kz', N'{year} жылдың айлары'),
    (N'document.legend.label', N'ru', N'Цвета состояний'),
    (N'document.legend.label', N'kz', N'Күй түстері'),
    (N'document.facts.lastCalculation', N'ru', N'Последний расчёт:'),
    (N'document.facts.lastCalculation', N'kz', N'Соңғы есептеу:'),
    (N'document.facts.changes', N'ru', N'Изменения:'),
    (N'document.facts.changes', N'kz', N'Өзгерістер:'),
    (N'document.next.title.decision', N'ru', N'Ваше решение'),
    (N'document.next.title.decision', N'kz', N'Сіздің шешіміңіз'),
    (N'document.next.title.next', N'ru', N'Следующий шаг'),
    (N'document.next.title.next', N'kz', N'Келесі қадам'),
    (N'document.next.title.none', N'ru', N'Действий не требуется'),
    (N'document.next.title.none', N'kz', N'Әрекет қажет емес'),
    (N'document.next.noApproval', N'ru', N'У этого шаблона нет подачи и утверждения.'),
    (N'document.next.noApproval', N'kz', N'Бұл үлгіде тапсыру мен бекіту жоқ.'),
    (N'document.next.decide', N'ru', N'Проверьте цифры, затем утвердите месяц или верните его в работу с причиной.'),
    (N'document.next.decide', N'kz', N'Сандарды тексеріңіз, содан кейін айды бекітіңіз немесе себебін көрсетіп жұмысқа қайтарыңыз.'),
    (N'document.next.submit', N'ru', N'Заполните месяц, проверьте его и подайте на утверждение.'),
    (N'document.next.submit', N'kz', N'Айды толтырып, тексеріп, бекітуге тапсырыңыз.'),
    (N'document.next.resubmit', N'ru', N'Исправьте то, что просил утверждающий, и подайте снова.'),
    (N'document.next.resubmit', N'kz', N'Бекітушінің сұрағанын түзетіп, қайта тапсырыңыз.'),
    (N'document.next.waitApprover', N'ru', N'Месяц подан и ждёт решения утверждающего.'),
    (N'document.next.waitApprover', N'kz', N'Ай тапсырылды және бекітушінің шешімін күтуде.'),
    (N'document.next.approved', N'ru', N'Месяц утверждён.'),
    (N'document.next.approved', N'kz', N'Ай бекітілді.'),
    (N'document.next.approvedReopen', N'ru', N'Месяц утверждён. Переоткрывайте для правок, только если цифры нужно изменить.'),
    (N'document.next.approvedReopen', N'kz', N'Ай бекітілді. Сандарды өзгерту қажет болса ғана түзету үшін қайта ашыңыз.'),
    (N'document.next.waitOwnerReturned', N'ru', N'Месяц возвращён в работу и ждёт исправления и повторной подачи владельцем.'),
    (N'document.next.waitOwnerReturned', N'kz', N'Ай жұмысқа қайтарылды және иесінің түзетіп, қайта тапсыруын күтуде.'),
    (N'document.next.waitOwnerDraft', N'ru', N'Месяц ещё не подан: ждёт подачи владельцем.'),
    (N'document.next.waitOwnerDraft', N'kz', N'Ай әлі тапсырылмаған: иесінің тапсыруын күтуде.'),
    (N'document.next.unknown', N'ru', N'Состояние месяца загружается.'),
    (N'document.next.unknown', N'kz', N'Айдың күйі жүктелуде.'),
    (N'document.next.openIssues', N'ru', N'Открыть проблемы'),
    (N'document.next.openIssues', N'kz', N'Мәселелерді ашу'),
    (N'document.idle.notSubmitted', N'ru', N'Ещё не подан'),
    (N'document.idle.notSubmitted', N'kz', N'Әлі тапсырылмаған'),
    (N'document.idle.waitingOwner', N'ru', N'Ждёт владельца'),
    (N'document.idle.waitingOwner', N'kz', N'Иесін күтуде'),
    (N'document.idle.waitingApprover', N'ru', N'Ждёт утверждающего'),
    (N'document.idle.waitingApprover', N'kz', N'Бекітушіні күтуде')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- DOC-header-redesign ── кінець секції ──
-- DOC-header-redesign ── en: шапка документа за макетом v5; ru/kz — порцією DOC-header-redesign вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'document.strip.label', N'en', N'Months of {year}', 1),
    (N'document.legend.label', N'en', N'Status colours', 1),
    (N'document.facts.lastCalculation', N'en', N'Last calculation:', 1),
    (N'document.facts.changes', N'en', N'Changes:', 1),
    (N'document.next.title.decision', N'en', N'Your decision', 1),
    (N'document.next.title.next', N'en', N'Next step', 1),
    (N'document.next.title.none', N'en', N'Nothing to do', 1),
    (N'document.next.noApproval', N'en', N'This template has no submission or approval.', 1),
    (N'document.next.decide', N'en', N'Check the figures, then approve the month or return it for edits with a reason.', 1),
    (N'document.next.submit', N'en', N'Fill in the month, check it, then submit it for approval.', 1),
    (N'document.next.resubmit', N'en', N'Correct what the approver asked for, then submit again.', 1),
    (N'document.next.waitApprover', N'en', N'The month is submitted and waits for the approver''s decision.', 1),
    (N'document.next.approved', N'en', N'The month is approved.', 1),
    (N'document.next.approvedReopen', N'en', N'The month is approved. Reopen it for edits only if the figures must change.', 1),
    (N'document.next.waitOwnerReturned', N'en', N'The month was returned for edits and waits for the owner to correct and resubmit it.', 1),
    (N'document.next.waitOwnerDraft', N'en', N'The month is not submitted yet: it waits for the owner to submit it.', 1),
    (N'document.next.unknown', N'en', N'The month''s status is loading.', 1),
    (N'document.next.openIssues', N'en', N'Open issues', 1),
    (N'document.idle.notSubmitted', N'en', N'Not submitted yet', 1),
    (N'document.idle.waitingOwner', N'en', N'Waiting for the owner', 1),
    (N'document.idle.waitingApprover', N'en', N'Waiting for the approver', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- DOC-header-redesign ── кінець секції ──
-- DOC-header-redesign ── змінені тексти наявних ключів (макет v5: «Reject» → «Return for edits», «Return for edits» → «Reopen
-- for edits», стан «Rejected» → «Returned», «Sheet:» → «This sheet:»). Нові бази беруть нове значення з базових файлів
-- (CATALOG-en-base.sql, D6-decide-month.sql, COLL-uidochead.sql); епілог оновлює наявні бази, лише поки там стоїть САМЕ старе
-- значення (правку адміністратора з /admin/ui-strings не затирає). ru/kz дій уже казали «повернути в роботу» / «переоткрыть». ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'workflow.reject', N'en', N'Reject', N'Return for edits'),
    (N'workflow.reopen', N'en', N'Return for edits', N'Reopen for edits'),
    (N'workflow.rejectTitle', N'en', N'Reject the sheet', N'Return the sheet for edits'),
    (N'workflow.reopenTitle', N'en', N'Return the sheet for edits', N'Reopen the sheet for edits'),
    (N'workflow.rejectPeriod', N'en', N'Reject: {period}', N'Return for edits: {period}'),
    (N'workflow.reopenPeriod', N'en', N'Return for edits: {period}', N'Reopen for edits: {period}'),
    (N'workflow.rejectPeriodTitle', N'en', N'Reject {period}', N'Return {period} for edits'),
    (N'workflow.reopenPeriodTitle', N'en', N'Return {period} for edits', N'Reopen {period} for edits'),
    (N'status.sheet.Rejected', N'en', N'Rejected', N'Returned'),
    (N'document.sheetStateLabel', N'en', N'Sheet:', N'This sheet:'),
    (N'document.sheetStateLabel', N'ru', N'Лист:', N'Этот лист:'),
    (N'document.sheetStateLabel', N'kz', N'Парақ:', N'Осы парақ:')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- DOC-header-redesign ── кінець секції ──
-- DOC-header-redesign ── прибрані ключі: меню «Month: …» панелі дій замінила смужка місяців (підпис і заголовок меню) ──
INSERT INTO #UiRemoved ([Key], Lang, OldVal)
SELECT v.[Key], v.Lang, v.OldVal
  FROM (VALUES
    (N'document.actionMonth.label', N'en', N'Month'),
    (N'document.actionMonth.label', N'ru', N'Месяц'),
    (N'document.actionMonth.label', N'kz', N'Ай'),
    (N'document.actionMonth.choose', N'en', N'Choose the month to act on'),
    (N'document.actionMonth.choose', N'ru', N'Выберите месяц, над которым выполняются действия'),
    (N'document.actionMonth.choose', N'kz', N'Әрекеттер орындалатын айды таңдаңыз')
       ) AS v ([Key], Lang, OldVal)
OPTION (RECOMPILE);
GO
-- DOC-header-redesign ── кінець секції ──
