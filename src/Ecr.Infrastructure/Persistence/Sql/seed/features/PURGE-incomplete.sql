-- PURGE:incomplete ── en: видалення проєкту порціями обірвалось — «видалення не завершено», «Продовжити видалення» (✎ b29 AC-5, 02.12) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-PRD-0409.purgeIncomplete',          N'en', N'Deletion of project {code} is NOT finished: {deleted} of {total} documents were deleted, then it stopped. The project stays in the list marked "deletion not finished" — open it and choose "Continue deletion".', 1),
    (N'projects.purge.incomplete',                 N'en', N'Deletion is not finished: {deleted} of {total} {total|document|documents} {deleted|was|were} already deleted. Enter the code and the reason again and continue — the rest will be deleted.', 1),
    (N'projects.purge.incomplete.badge',           N'en', N'Deletion not finished ({deleted} of {total})', 1),
    (N'projects.purge.continue',                   N'en', N'Continue deletion', 1),
    (N'projects.lifecycle.purge.continue',         N'en', N'Continue deletion…', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PURGE:incomplete ── кінець секції ──

-- PURGE:incomplete ── ru/kz ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-PRD-0409.purgeIncomplete',          N'ru', N'Удаление проекта {code} НЕ завершено: удалено {deleted} из {total} документов, затем оно остановилось. Проект остаётся в списке с пометкой «удаление не завершено» — откройте его и выберите «Продолжить удаление».'),
    (N'err.ECR-PRD-0409.purgeIncomplete',          N'kz', N'{code} жобасын жою аяқталған жоқ: {total} құжаттың {deleted} жойылды, содан кейін тоқтады. Жоба тізімде «жою аяқталмаған» белгісімен қалады — оны ашып, «Жоюды жалғастыру» таңдаңыз.'),
    (N'projects.purge.incomplete',                 N'ru', N'Удаление не завершено: уже удалено {deleted} из {total} {total|документа|документов}. Введите код и причину снова и продолжите — остальное будет удалено.'),
    (N'projects.purge.incomplete',                 N'kz', N'Жою аяқталған жоқ: {total} құжаттың {deleted} жойылды. Кодты және себепті қайта енгізіп, жалғастырыңыз — қалғаны жойылады.'),
    (N'projects.purge.incomplete.badge',           N'ru', N'Удаление не завершено ({deleted} из {total})'),
    (N'projects.purge.incomplete.badge',           N'kz', N'Жою аяқталмаған ({total} ішінен {deleted})'),
    (N'projects.purge.continue',                   N'ru', N'Продолжить удаление'),
    (N'projects.purge.continue',                   N'kz', N'Жоюды жалғастыру'),
    (N'projects.lifecycle.purge.continue',         N'ru', N'Продолжить удаление…'),
    (N'projects.lifecycle.purge.continue',         N'kz', N'Жоюды жалғастыру…')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PURGE:incomplete ── кінець секції ──
