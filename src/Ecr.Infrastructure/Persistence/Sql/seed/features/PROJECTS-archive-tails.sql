-- PROJECTS:archive-tails ── ✎ project-window (етап 7, порція 2, хвости): попередній перегляд нічного перенесення в «Archive settings…», скасування повернення, текст відмови повернення ──
-- ⚠ kz — робочий переклад, на звірку термінологу. {projects} — коди проєктів року через кому.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'projects.archiveTransferPreview.title', N'en', N'What moves to the archive tonight', 1),
    (N'projects.archiveTransferPreview.loading', N'en', N'Checking which years are ready…', 1),
    (N'projects.archiveTransferPreview.empty', N'en', N'Nothing: no year is ready to be moved yet.', 1),
    (N'projects.archiveTransferPreview.off', N'en', N'The transfer is switched off. These years would move on the first night after it is switched on.', 1),
    (N'projects.archiveTransferPreview.year', N'en', N'Year {year}: {projects}', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'projects.archiveTransferPreview.title', N'ru', N'Что будет перенесено в архив ближайшей ночью'),
    (N'projects.archiveTransferPreview.title', N'kz', N'Ең жақын түнде мұрағатқа не көшіріледі'),
    (N'projects.archiveTransferPreview.loading', N'ru', N'Проверяем, какие годы готовы…'),
    (N'projects.archiveTransferPreview.loading', N'kz', N'Қай жылдар дайын екені тексерілуде…'),
    (N'projects.archiveTransferPreview.empty', N'ru', N'Ничего: ни один год ещё не готов к переносу.'),
    (N'projects.archiveTransferPreview.empty', N'kz', N'Ештеңе: әзірге бірде-бір жыл көшіруге дайын емес.'),
    (N'projects.archiveTransferPreview.off', N'ru', N'Перенос выключен. Эти годы будут перенесены в первую ночь после его включения.'),
    (N'projects.archiveTransferPreview.off', N'kz', N'Тасымалдау өшірулі. Бұл жылдар ол қосылғаннан кейінгі алғашқы түнде көшіріледі.'),
    (N'projects.archiveTransferPreview.year', N'ru', N'{year} год: {projects}'),
    (N'projects.archiveTransferPreview.year', N'kz', N'{year} жыл: {projects}')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- ✎ Скасування поставленого нічного повернення з архіву (DELETE /projects/{id}/unarchive): кнопка біля позначки на вкладці
-- Lifecycle і відмови обробника. {code}/{projectCode} — код проєкту.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'projects.unarchiveCancel.action', N'en', N'Cancel return', 1),
    (N'projects.unarchiveCancel.title', N'en', N'Cancel the return of {code} from the archive?', 1),
    (N'projects.unarchiveCancel.text', N'en', N'The return planned for tonight will not run and the project stays archived. The return can be requested again later.', 1),
    (N'projects.unarchiveCancel.done', N'en', N'Return from the archive cancelled', 1),
    (N'err.ECR-PRD-0409.unarchiveNotPending', N'en', N'No return of project {projectCode} from the archive is scheduled.', 1),
    (N'err.ECR-PRD-0409.unarchiveCancelTooLate', N'en', N'Night maintenance has already started: the return of project {projectCode} from the archive can no longer be cancelled.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'projects.unarchiveCancel.action', N'ru', N'Отменить возврат'),
    (N'projects.unarchiveCancel.action', N'kz', N'Қайтаруды болдырмау'),
    (N'projects.unarchiveCancel.title', N'ru', N'Отменить возврат {code} из архива?'),
    (N'projects.unarchiveCancel.title', N'kz', N'{code} жобасын мұрағаттан қайтаруды болдырмау керек пе?'),
    (N'projects.unarchiveCancel.text', N'ru', N'Возврат, запланированный на эту ночь, не выполнится, проект останется в архиве. Возврат можно запросить снова позже.'),
    (N'projects.unarchiveCancel.text', N'kz', N'Осы түнге жоспарланған қайтару орындалмайды, жоба мұрағатта қалады. Қайтаруды кейін қайта сұрауға болады.'),
    (N'projects.unarchiveCancel.done', N'ru', N'Возврат из архива отменён'),
    (N'projects.unarchiveCancel.done', N'kz', N'Мұрағаттан қайтару тоқтатылды'),
    (N'err.ECR-PRD-0409.unarchiveNotPending', N'ru', N'Возврат проекта {projectCode} из архива не запланирован.'),
    (N'err.ECR-PRD-0409.unarchiveNotPending', N'kz', N'{projectCode} жобасын мұрағаттан қайтару жоспарланбаған.'),
    (N'err.ECR-PRD-0409.unarchiveCancelTooLate', N'ru', N'Ночное обслуживание уже началось: возврат проекта {projectCode} из архива больше нельзя отменить.'),
    (N'err.ECR-PRD-0409.unarchiveCancelTooLate', N'kz', N'Түнгі қызмет көрсету басталып кетті: {projectCode} жобасын мұрағаттан қайтаруды енді болдырмау мүмкін емес.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- ✎ Власний текст відмови «повернути з архіву» без видимості всіх документів (раніше — текст архівації).
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-AUTH-0403.unarchiveNeedsViewAll', N'en', N'Only someone who sees all documents of project "{projectId}" (the Document.ViewAll permission) or an administrator can return it from the archive.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-AUTH-0403.unarchiveNeedsViewAll', N'ru', N'Вернуть проект «{projectId}» из архива может только тот, кто видит все его документы (право «Document.ViewAll»), или администратор.'),
    (N'err.ECR-AUTH-0403.unarchiveNeedsViewAll', N'kz', N'«{projectId}» жобасын оның барлық құжаттарын көретін адам («Document.ViewAll» құқығы) немесе әкімші ғана мұрағаттан қайтара алады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PROJECTS:archive-tails ── кінець секції ──
