-- PROJECTS:restore-retry ── ✎ restore-retry (етап 7, порція 2): автоматичний повтор нічного повернення з архіву після збою ──
-- Технічний збій повернення не закриває запит, поки спроб менше за 3 (`ArchiveRestoreRetry.MaxAttempts`): лист «буде повтор»
-- тому, хто просив, і власнику проєкту (без нього — ролям з керуванням); позначка вкладки Lifecycle — з номером повторної
-- спроби. ⚠ kz — робочий переклад, на звірку термінологу. {projects} — код проєкту; {error} — номер помилки бази чи тип
-- винятку, без тексту; {attempt} — номер НАСТУПНОЇ спроби; {maxAttempts}/{max} — 3.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'notifications.archiveTransfer.restoreRetrying.subject', N'en', N'ECR: return of project {projects} from the archive failed, it will be retried', 1),
    (N'notifications.archiveTransfer.restoreRetrying.body', N'en', N'Project {projects} (year {year}) could not be returned from the archive tonight ({error}). The project stays archived. The request stays queued and will be retried automatically next night (attempt {attempt} of {maxAttempts}). Until then the return can be cancelled on the project page.', 1),
    (N'projects.unarchiveRetry.pending', N'en', N'Return scheduled for tonight (retry {attempt} of {max})', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'notifications.archiveTransfer.restoreRetrying.subject', N'ru', N'ECR: вернуть проект {projects} из архива не удалось, будет повторная попытка'),
    (N'notifications.archiveTransfer.restoreRetrying.subject', N'kz', N'ECR: {projects} жобасын мұрағаттан қайтару сәтсіз аяқталды, қайта әрекет жасалады'),
    (N'notifications.archiveTransfer.restoreRetrying.body', N'ru', N'Проект {projects} (год {year}) этой ночью не удалось вернуть из архива ({error}). Проект остаётся в архиве. Запрос остаётся в очереди и будет автоматически повторён следующей ночью (попытка {attempt} из {maxAttempts}). До тех пор возврат можно отменить на странице проекта.'),
    (N'notifications.archiveTransfer.restoreRetrying.body', N'kz', N'{projects} жобасын ({year} жыл) бүгін түнде мұрағаттан қайтару мүмкін болмады ({error}). Жоба мұрағатта қалады. Сұрау кезекте қалады және келесі түнде автоматты түрде қайталанады ({maxAttempts} әрекеттің {attempt}-сі). Оған дейін қайтаруды жоба бетінде болдырмауға болады.'),
    (N'projects.unarchiveRetry.pending', N'ru', N'Возврат запланирован на ночь (повторная попытка {attempt} из {max})'),
    (N'projects.unarchiveRetry.pending', N'kz', N'Қайтару түнге жоспарланған (қайта әрекет: {attempt} / {max})')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PROJECTS:restore-retry ── кінець секції ──

-- PROJECTS:restore-retry ── змінені тексти наявних ключів (нове значення стоїть і в джерелі MERGE — PROJECTS-unarchive.sql; епілог оновлює, лише поки в базі старе) ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'notifications.archiveTransfer.restoreFailed.body', N'en',
     N'Project {projects} (year {year}) could not be returned from the archive ({error}). The project stays archived; an administrator should check the maintenance log, after which the return can be requested again.',
     N'Project {projects} (year {year}) could not be returned from the archive ({error}; attempts made: {attempts}). The project stays archived; an administrator should check the maintenance log, after which the return can be requested again.'),
    (N'notifications.archiveTransfer.restoreFailed.body', N'ru',
     N'Проект {projects} (год {year}) не удалось вернуть из архива ({error}). Проект остаётся в архиве; администратору следует проверить журнал обслуживания, после чего возврат можно запросить снова.',
     N'Проект {projects} (год {year}) не удалось вернуть из архива ({error}; сделано попыток: {attempts}). Проект остаётся в архиве; администратору следует проверить журнал обслуживания, после чего возврат можно запросить снова.'),
    (N'notifications.archiveTransfer.restoreFailed.body', N'kz',
     N'{projects} жобасын ({year} жыл) мұрағаттан қайтару мүмкін болмады ({error}). Жоба мұрағатта қалады; әкімші қызмет көрсету журналын тексеруі керек, содан кейін қайтаруды қайта сұрауға болады.',
     N'{projects} жобасын ({year} жыл) мұрағаттан қайтару мүмкін болмады ({error}; жасалған әрекеттер: {attempts}). Жоба мұрағатта қалады; әкімші қызмет көрсету журналын тексеруі керек, содан кейін қайтаруды қайта сұрауға болады.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
