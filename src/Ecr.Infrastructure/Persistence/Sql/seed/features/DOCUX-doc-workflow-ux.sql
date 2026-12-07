-- DOCUX:doc-workflow-ux ── ru/kz: панель дій, підтвердження, повернення, ввід чисел, коди, видалення (integ-fx-doc-workflow-ux) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'workflow.submitEarlierPeriod', N'ru', N'Ещё не подан более ранний период — {period}'),
    (N'workflow.submitEarlierPeriod', N'kz', N'Одан бұрынғы кезең әлі тапсырылмаған — {period}'),
    (N'document.banner.reasonLabel', N'ru', N'Причина'),
    (N'document.banner.reasonLabel', N'kz', N'Себеп'),
    (N'document.banner.returnedBy', N'ru', N'Возвращено в работу {date}, {name}'),
    (N'document.banner.returnedBy', N'kz', N'{date} жұмысқа қайтарылды, {name}'),
    (N'document.banner.returnedNext', N'ru', N'Исправьте цифры с учётом причины, проверьте лист и отправьте его снова.'),
    (N'document.banner.returnedNext', N'kz', N'Себепті ескеріп сандарды түзетіңіз, парақты тексеріп, қайта жіберіңіз.'),
    (N'workflow.confirmIssues', N'ru', N'Лист рассчитан с проблемами ({count}): часть цифр может быть не посчитана или устарела. Можно продолжить; сначала посмотрите Issues.'),
    (N'workflow.confirmIssues', N'kz', N'Парақ мәселелермен есептелді ({count}): кейбір сандар есептелмеген немесе ескірген болуы мүмкін. Жалғастыруға болады; алдымен Issues қараңыз.'),
    (N'grid.numberInput.format', N'ru', N'«{column}»: введите число (например 12,5). Значение не сохранено.'),
    (N'grid.numberInput.format', N'kz', N'«{column}»: санды енгізіңіз (мысалы 12,5). Мән сақталмады.'),
    (N'grid.numberInput.ambiguous', N'ru', N'«{column}»: число читается двумя способами (1,234). Запишите его однозначно: 1234 или 1.234. Значение не сохранено.'),
    (N'grid.numberInput.ambiguous', N'kz', N'«{column}»: сан екі түрлі оқылады (1,234). Оны анық жазыңыз: 1234 немесе 1.234. Мән сақталмады.'),
    (N'grid.numberInput.range', N'ru', N'«{column}»: число вне допустимого диапазона. Значение не сохранено.'),
    (N'grid.numberInput.range', N'kz', N'«{column}»: сан рұқсат етілген диапазоннан тыс. Мән сақталмады.'),
    (N'grid.numberInput.digits', N'ru', N'«{column}»: слишком много цифр (не более {max} значащих). Значение не сохранено.'),
    (N'grid.numberInput.digits', N'kz', N'«{column}»: цифрлар тым көп (мәнді цифр {max}-тен аспауы керек). Мән сақталмады.'),
    (N'grid.discardUnsaved', N'ru', N'Отбросить несохранённое ({count})'),
    (N'grid.discardUnsaved', N'kz', N'Сақталмағанды болдырмау ({count})'),
    (N'inspector.diffWas', N'ru', N'Было'),
    (N'inspector.diffWas', N'kz', N'Болған'),
    (N'inspector.diffNow', N'ru', N'Стало'),
    (N'inspector.diffNow', N'kz', N'Болды'),
    (N'inspector.issues.calc.unmatched.whyCodes', N'ru', N'Ни одно правило методологии не подходит к кодам этих строк. Допустимые коды: {codes}.'),
    (N'inspector.issues.calc.unmatched.whyCodes', N'kz', N'Әдістеме ережелерінің ешқайсысы бұл жолдардың кодтарына сәйкес келмейді. Рұқсат етілген кодтар: {codes}.'),
    (N'err.ECR-DOC-0409.deleteHasHistory.title', N'ru', N'Документ уже проходил согласование'),
    (N'err.ECR-DOC-0409.deleteHasHistory.title', N'kz', N'Құжат келісуден өтіп қойған')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- DOCUX:doc-workflow-ux ── кінець секції ──
-- DOCUX:doc-workflow-ux ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'workflow.submitEarlierPeriod', N'en', N'An earlier period is still not submitted: {period}', 1),
    (N'document.banner.reasonLabel', N'en', N'Reason', 1),
    (N'document.banner.returnedBy', N'en', N'Returned for edits {date} by {name}', 1),
    (N'document.banner.returnedNext', N'en', N'Correct the figures as the reason says, validate the sheet and submit it again.', 1),
    (N'workflow.confirmIssues', N'en', N'The sheet is calculated with issues ({count}): some figures may be missing or outdated. You can continue; check Issues first.', 1),
    (N'grid.numberInput.format', N'en', N'“{column}”: enter a number (for example 12.5). The value was not saved.', 1),
    (N'grid.numberInput.ambiguous', N'en', N'“{column}”: the number reads two ways (1,234). Write it unambiguously: 1234 or 1.234. The value was not saved.', 1),
    (N'grid.numberInput.range', N'en', N'“{column}”: the number is out of range. The value was not saved.', 1),
    (N'grid.numberInput.digits', N'en', N'“{column}”: too many digits (at most {max} significant). The value was not saved.', 1),
    (N'grid.discardUnsaved', N'en', N'Discard unsaved ({count})', 1),
    (N'inspector.diffWas', N'en', N'Was', 1),
    (N'inspector.diffNow', N'en', N'Now', 1),
    (N'inspector.issues.calc.unmatched.whyCodes', N'en', N'No methodology rule matches the codes of these rows. Allowed codes: {codes}.', 1),
    (N'err.ECR-DOC-0409.deleteHasHistory.title', N'en', N'The document has already been through approval', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- DOCUX:doc-workflow-ux ── кінець секції ──
