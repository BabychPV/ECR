-- COLL:fv1315 ── ru/kz залежності розкладу збору від іншого розкладу (ФВ-13.15); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-REQ-0422.collectionScheduleDependencyNotFound', N'ru', N'Расписания, от которого должно зависеть это расписание, не существует.'),
    (N'err.ECR-REQ-0422.collectionScheduleDependencyNotFound', N'kz', N'Бұл жоспар тәуелді болуы тиіс жоспар жоқ.'),
    (N'err.ECR-REQ-0422.collectionScheduleDependencyOtherSource', N'ru', N'Расписание может зависеть только от расписания того же подключения.'),
    (N'err.ECR-REQ-0422.collectionScheduleDependencyOtherSource', N'kz', N'Жоспар тек сол қосылымның жоспарына тәуелді бола алады.'),
    (N'err.ECR-REQ-0422.collectionScheduleDependencyCycle', N'ru', N'Эта зависимость замкнула бы цикл: другое расписание уже зависит от этого.'),
    (N'err.ECR-REQ-0422.collectionScheduleDependencyCycle', N'kz', N'Бұл тәуелділік циклді тұйықтайды: екінші жоспар бұған әлдеқашан тәуелді.'),
    (N'jobs.collectionDependencyWaiting', N'ru', N'На этот раз ничего не прочитано: расписание, которое должно сработать первым, ещё не выполнилось успешно. Следующий запуск попробует снова.'),
    (N'jobs.collectionDependencyWaiting', N'kz', N'Бұл жолы ештеңе оқылмады: алдымен орындалуы тиіс жоспар әлі сәтті аяқталған жоқ. Келесі іске қосу қайта көреді.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- COLL:fv1315 ── кінець секції ──

-- COLL:fv1315 ── Залежність розкладу збору від іншого розкладу того ж з'єднання (ФВ-13.15, `CollectionScheduleDependencyRules`, `CollectionJob`) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-REQ-0422.collectionScheduleDependencyNotFound', N'en', N'The schedule this one should depend on does not exist.', 1),
    (N'err.ECR-REQ-0422.collectionScheduleDependencyOtherSource', N'en', N'A schedule can depend only on a schedule of the same connection.', 1),
    (N'err.ECR-REQ-0422.collectionScheduleDependencyCycle', N'en', N'This dependency would close a cycle: the other schedule already depends on this one.', 1),
    (N'jobs.collectionDependencyWaiting', N'en', N'Nothing was read this time: the schedule that has to run first has not succeeded yet. The next run tries again.', 1)
    -- ru/kz — окремою порцією `I18N` (COLL:fv1315).
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:fv1315 ── кінець секції ──
