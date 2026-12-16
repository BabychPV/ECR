-- PROJECTS:unarchive ── ✎ project-window (етап 7, порція 2, P8a, §10.5): повернення проєкту з архіву в роботу ──
-- Право `Project.Unarchive` (рядок каталогу — у 00-prelude.sql, секція PROJECTS:unarchive; тут лише назви), тексти відмов
-- обробника й листи результату. ⚠ kz — робочий переклад, на звірку термінологу. {windowEnds} — останній день вікна (дата
-- майданчика), {error} — номер помилки бази («SQL 50011»), без тексту. ✎ restore-retry: {attempts} у «не вдалося» — скільки
-- нічних спроб зроблено (зміну тексту наявних баз несе PROJECTS-restore-retry.sql, #UiChanged).
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'permission.Project.Unarchive', N'en', N'Return a project from the archive to work', 1),
    (N'err.ECR-REQ-0422.unarchiveReasonRequired', N'en', N'Enter the reason for returning the project from the archive (up to {max} characters).', 1),
    (N'err.ECR-REQ-0422.unarchiveWindowTooShort', N'en', N'The new project window must last at least until {minDate}. Choose a longer window offset.', 1),
    (N'err.ECR-PRD-0409.unarchiveNotArchived', N'en', N'Only an archived project can be returned to work; the project is {status}.', 1),
    (N'err.ECR-PRD-0409.unarchiveInProgress', N'en', N'Project {projectCode} is being moved to or from the archive right now. Try again when it is finished.', 1),
    (N'err.ECR-PRD-0409.unarchivePending', N'en', N'The return of project {projectCode} from the archive is already scheduled for the coming night.', 1),
    (N'notifications.archiveTransfer.unarchived.subject', N'en', N'ECR: project {projects} is back from the archive', 1),
    (N'notifications.archiveTransfer.unarchived.body', N'en', N'Project {projects} (year {year}) has been returned from the archive to work. Reason: {reason}. The project window now lasts until {windowEnds}. If the year had already been moved to the archive storage, its data are back in the working storage for all projects of that year; the other projects stay archived.', 1),
    (N'notifications.archiveTransfer.restoreFailed.subject', N'en', N'ECR: return of project {projects} from the archive failed', 1),
    (N'notifications.archiveTransfer.restoreFailed.body', N'en', N'Project {projects} (year {year}) could not be returned from the archive ({error}; attempts made: {attempts}). The project stays archived; an administrator should check the maintenance log, after which the return can be requested again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'permission.Project.Unarchive', N'ru', N'Возвращать проект из архива в работу'),
    (N'permission.Project.Unarchive', N'kz', N'Жобаны мұрағаттан жұмысқа қайтару'),
    (N'err.ECR-REQ-0422.unarchiveReasonRequired', N'ru', N'Укажите причину возврата проекта из архива (до {max} символов).'),
    (N'err.ECR-REQ-0422.unarchiveReasonRequired', N'kz', N'Жобаны мұрағаттан қайтару себебін көрсетіңіз ({max} таңбаға дейін).'),
    (N'err.ECR-REQ-0422.unarchiveWindowTooShort', N'ru', N'Новое окно проекта должно длиться не меньше чем до {minDate}. Выберите большее смещение окна.'),
    (N'err.ECR-REQ-0422.unarchiveWindowTooShort', N'kz', N'Жобаның жаңа терезесі кемінде {minDate} дейін созылуы керек. Терезенің үлкенірек ығысуын таңдаңыз.'),
    (N'err.ECR-PRD-0409.unarchiveNotArchived', N'ru', N'Вернуть в работу можно только архивный проект; состояние проекта — {status}.'),
    (N'err.ECR-PRD-0409.unarchiveNotArchived', N'kz', N'Жұмысқа тек мұрағаттағы жобаны қайтаруға болады; жобаның күйі — {status}.'),
    (N'err.ECR-PRD-0409.unarchiveInProgress', N'ru', N'Проект {projectCode} сейчас переносится в архив или из архива. Повторите, когда перенос завершится.'),
    (N'err.ECR-PRD-0409.unarchiveInProgress', N'kz', N'{projectCode} жобасы қазір мұрағатқа немесе мұрағаттан көшірілуде. Көшіру аяқталғанда қайталаңыз.'),
    (N'err.ECR-PRD-0409.unarchivePending', N'ru', N'Возврат проекта {projectCode} из архива уже запланирован на ближайшую ночь.'),
    (N'err.ECR-PRD-0409.unarchivePending', N'kz', N'{projectCode} жобасын мұрағаттан қайтару ең жақын түнге жоспарланған.'),
    (N'notifications.archiveTransfer.unarchived.subject', N'ru', N'ECR: проект {projects} возвращён из архива'),
    (N'notifications.archiveTransfer.unarchived.subject', N'kz', N'ECR: {projects} жобасы мұрағаттан қайтарылды'),
    (N'notifications.archiveTransfer.unarchived.body', N'ru', N'Проект {projects} (год {year}) возвращён из архива в работу. Причина: {reason}. Окно проекта теперь длится до {windowEnds}. Если год уже был перенесён в архивное хранилище, его данные снова в рабочем хранилище для всех проектов этого года; остальные проекты остаются в архиве.'),
    (N'notifications.archiveTransfer.unarchived.body', N'kz', N'{projects} жобасы ({year} жыл) мұрағаттан жұмысқа қайтарылды. Себебі: {reason}. Жоба терезесі енді {windowEnds} дейін созылады. Егер жыл мұрағат қоймасына көшірілген болса, оның деректері сол жылдың барлық жобалары үшін қайтадан жұмыс қоймасында; қалған жобалар мұрағатта қалады.'),
    (N'notifications.archiveTransfer.restoreFailed.subject', N'ru', N'ECR: вернуть проект {projects} из архива не удалось'),
    (N'notifications.archiveTransfer.restoreFailed.subject', N'kz', N'ECR: {projects} жобасын мұрағаттан қайтару сәтсіз аяқталды'),
    (N'notifications.archiveTransfer.restoreFailed.body', N'ru', N'Проект {projects} (год {year}) не удалось вернуть из архива ({error}; сделано попыток: {attempts}). Проект остаётся в архиве; администратору следует проверить журнал обслуживания, после чего возврат можно запросить снова.'),
    (N'notifications.archiveTransfer.restoreFailed.body', N'kz', N'{projects} жобасын ({year} жыл) мұрағаттан қайтару мүмкін болмады ({error}; жасалған әрекеттер: {attempts}). Жоба мұрағатта қалады; әкімші қызмет көрсету журналын тексеруі керек, содан кейін қайтаруды қайта сұрауға болады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PROJECTS:unarchive ── кінець секції ──
