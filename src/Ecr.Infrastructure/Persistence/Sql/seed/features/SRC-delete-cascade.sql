-- SRC:delete-cascade ── ✎ integ-source-delete-cascade: видалення з'єднання, сутності збору й потоку (кошик 30 днів + блок) ──
-- Тексти відмов (messageKey з SourceDeleteKeys) і підпис задачі стирання. Підписи діалогу й кошика — секція «UI» нижче.
-- SRC:delete-cascade ── кінець секції ──
-- SRC:delete-cascade ── ru/kz ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-JOB-0409.sourceDeleteApproved', N'ru', N'Удаление заблокировано: есть согласованные данные — {list}. Сначала верните эти месяцы или документы в работу.'),
    (N'err.ECR-JOB-0409.sourceDeleteApproved', N'kz', N'Жою бұғатталды: келісілген деректер бар — {list}. Алдымен осы айларды немесе құжаттарды жұмысқа қайтарыңыз.'),
    (N'err.ECR-JOB-0409.sourceDeleteArchived', N'ru', N'Удаление заблокировано: есть архивные данные — {list}. Архив не изменяется и не удаляется.'),
    (N'err.ECR-JOB-0409.sourceDeleteArchived', N'kz', N'Жою бұғатталды: мұрағаттық деректер бар — {list}. Мұрағат өзгертілмейді және жойылмайды.'),
    (N'err.ECR-JOB-0409.sourceDeleteStreamValue', N'ru', N'Удаление заблокировано: методики читают этот поток через STREAMVALUE — {list}. Сначала измените эти методики.'),
    (N'err.ECR-JOB-0409.sourceDeleteStreamValue', N'kz', N'Жою бұғатталды: әдістемелер бұл ағынды STREAMVALUE арқылы оқиды — {list}. Алдымен осы әдістемелерді өзгертіңіз.'),
    (N'err.ECR-JOB-0409.deleteBusy', N'ru', N'Сейчас идёт сбор, синхронизация или расчёт ({list}). Повторите, когда он закончится.'),
    (N'err.ECR-JOB-0409.deleteBusy', N'kz', N'Қазір жинау, синхрондау немесе есептеу жүріп жатыр ({list}). Ол аяқталғанда қайталаңыз.'),
    (N'err.ECR-JOB-0409.deleteImpactChanged', N'ru', N'Список последствий изменился после того, как вы его открыли. Просмотрите его ещё раз.'),
    (N'err.ECR-JOB-0409.deleteImpactChanged', N'kz', N'Салдарлар тізімі сіз оны ашқаннан кейін өзгерді. Оны қайта қараңыз.'),
    (N'err.ECR-JOB-0409.sourceDeleteChanged', N'ru', N'Объект изменили после того, как вы открыли список. Просмотрите его ещё раз.'),
    (N'err.ECR-JOB-0409.sourceDeleteChanged', N'kz', N'Нысанды сіз тізімді ашқаннан кейін өзгертті. Оны қайта қараңыз.'),
    (N'err.ECR-JOB-0409.sourceRestoreExpired', N'ru', N'Данные уже удаляются окончательно — восстановить нельзя.'),
    (N'err.ECR-JOB-0409.sourceRestoreExpired', N'kz', N'Деректер біржола жойылып жатыр — қалпына келтіру мүмкін емес.'),
    (N'err.ECR-JOB-0409.sourceRestoreParentDeleted', N'ru', N'Сначала восстановите подключение или сущность, к которым относится «{name}».'),
    (N'err.ECR-JOB-0409.sourceRestoreParentDeleted', N'kz', N'Алдымен «{name}» жататын қосылымды немесе нысанды қалпына келтіріңіз.'),
    (N'err.ECR-REQ-0422.sourceDeleteNameMismatch', N'ru', N'Введите точное название «{name}», чтобы подтвердить удаление.'),
    (N'err.ECR-REQ-0422.sourceDeleteNameMismatch', N'kz', N'Жоюды растау үшін «{name}» атауын дәл енгізіңіз.'),
    (N'err.ECR-REQ-0422.sourceDeleteReasonRequired', N'ru', N'Укажите причину удаления (до {maxLength} символов).'),
    (N'err.ECR-REQ-0422.sourceDeleteReasonRequired', N'kz', N'Жою себебін көрсетіңіз ({maxLength} таңбаға дейін).'),
    (N'err.ECR-REQ-0422.sourceDeleteIfMatch', N'ru', N'Откройте список последствий заново: в запросе нет версии того, что вы просмотрели.'),
    (N'err.ECR-REQ-0422.sourceDeleteIfMatch', N'kz', N'Салдарлар тізімін қайта ашыңыз: сұраныста сіз қараған нұсқа жоқ.'),
    (N'err.ECR-INT-0404.sourceDeleted', N'ru', N'Объект уже удалён и находится в корзине.'),
    (N'err.ECR-INT-0404.sourceDeleted', N'kz', N'Нысан жойылған және себетте тұр.'),
    (N'err.ECR-INT-0404.sourceDeleteTarget', N'ru', N'Объект {id} не найден.'),
    (N'err.ECR-INT-0404.sourceDeleteTarget', N'kz', N'{id} нысаны табылмады.'),
    (N'jobs.kind.sourceDeletionPurge', N'ru', N'Окончательное удаление из корзины'),
    (N'jobs.kind.sourceDeletionPurge', N'kz', N'Себеттен біржола жою')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- SRC:delete-cascade ── кінець секції ──

-- SRC:delete-cascade ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-JOB-0409.sourceDeleteApproved', N'en', N'Deletion is blocked: approved data uses it — {list}. Reopen these months or documents first.', 1),
    (N'err.ECR-JOB-0409.sourceDeleteArchived', N'en', N'Deletion is blocked: archived data uses it — {list}. Archived data is never changed or deleted.', 1),
    (N'err.ECR-JOB-0409.sourceDeleteStreamValue', N'en', N'Deletion is blocked: methodologies read this stream with STREAMVALUE — {list}. Change those methodologies first.', 1),
    (N'err.ECR-JOB-0409.deleteBusy', N'en', N'Collection, sync or calculation is running now ({list}). Try again when it finishes.', 1),
    (N'err.ECR-JOB-0409.deleteImpactChanged', N'en', N'What will be deleted changed after you opened the list. Review it again.', 1),
    (N'err.ECR-JOB-0409.sourceDeleteChanged', N'en', N'Someone changed this object after you opened the list. Review it again.', 1),
    (N'err.ECR-JOB-0409.sourceRestoreExpired', N'en', N'It is already being purged and can no longer be restored.', 1),
    (N'err.ECR-JOB-0409.sourceRestoreParentDeleted', N'en', N'Restore the connection or entity that “{name}” belongs to first.', 1),
    (N'err.ECR-REQ-0422.sourceDeleteNameMismatch', N'en', N'Type the exact name “{name}” to confirm the deletion.', 1),
    (N'err.ECR-REQ-0422.sourceDeleteReasonRequired', N'en', N'State the reason for the deletion (up to {maxLength} characters).', 1),
    (N'err.ECR-REQ-0422.sourceDeleteIfMatch', N'en', N'Open the list of consequences again: the request carries no version of what you reviewed.', 1),
    (N'err.ECR-INT-0404.sourceDeleted', N'en', N'It is already deleted and is in the trash.', 1),
    (N'err.ECR-INT-0404.sourceDeleteTarget', N'en', N'Object {id} was not found.', 1),
    (N'jobs.kind.sourceDeletionPurge', N'en', N'Trash purge', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- SRC:delete-cascade ── кінець секції ──
