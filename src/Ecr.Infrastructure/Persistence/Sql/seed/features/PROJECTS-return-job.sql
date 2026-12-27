-- PROJECTS:return-job ── H14: the long return of a project from the archive is a job; its progress, its end and what to do next ──
-- {done}/{total} - parts of the work, not months: a month may be one the reader has no right to. {error} - the reason, already in the
-- language of the reader.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.kind.unarchiveProject', N'en', N'Return of a project from the archive', 1),
    (N'jobs.unarchiveChecking', N'en', N'Checking the project', 1),
    (N'jobs.unarchiveMarking', N'en', N'Keeping the numbers people typed: {done} of {total} parts done', 1),
    (N'projects.unarchiveReturn.started', N'en', N'The return from the archive has started. This page shows its progress.', 1),
    (N'projects.unarchiveReturn.running', N'en', N'The project is being returned from the archive', 1),
    (N'projects.unarchiveReturn.runningHint', N'en', N'The project stays closed until the end: first the numbers people typed are marked, so that a load from the source does not write over them. It can take several minutes. You may leave this page. Whoever started the return can stop it in My tasks; then the project stays in the archive.', 1),
    (N'projects.unarchiveReturn.runningReason', N'en', N'The project is already being returned from the archive. Wait until it ends: the progress is above.', 1),
    (N'projects.unarchiveReturn.failed', N'en', N'The project was not returned from the archive and nothing in it has changed. Reason: {error} When the reason is removed, press Return from archive again.', 1),
    (N'projects.unarchiveReturn.stopped', N'en', N'The return from the archive was stopped before its end. The project is still in the archive and nothing in it has changed. To open it, press Return from archive again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.kind.unarchiveProject', N'ru', N'Возврат проекта из архива'),
    (N'jobs.kind.unarchiveProject', N'kz', N'Жобаны мұрағаттан қайтару'),
    (N'jobs.unarchiveChecking', N'ru', N'Проверка проекта'),
    (N'jobs.unarchiveChecking', N'kz', N'Жобаны тексеру'),
    (N'jobs.unarchiveMarking', N'ru', N'Сохраняем числа, введённые людьми: готово частей {done} из {total}'),
    (N'jobs.unarchiveMarking', N'kz', N'Адамдар енгізген сандар сақталуда: {total} бөліктің {done} бөлігі дайын'),
    (N'projects.unarchiveReturn.started', N'ru', N'Возврат из архива начат. Ход виден на этой странице.'),
    (N'projects.unarchiveReturn.started', N'kz', N'Мұрағаттан қайтару басталды. Барысы осы бетте көрінеді.'),
    (N'projects.unarchiveReturn.running', N'ru', N'Проект возвращается из архива'),
    (N'projects.unarchiveReturn.running', N'kz', N'Жоба мұрағаттан қайтарылуда'),
    (N'projects.unarchiveReturn.runningHint', N'ru', N'До конца возврата проект закрыт: сначала отмечаются числа, введённые людьми, чтобы загрузка из источника их не перезаписала. Это может занять несколько минут. Страницу можно закрыть. Тот, кто начал возврат, может остановить его в «Моих задачах»; тогда проект останется в архиве.'),
    (N'projects.unarchiveReturn.runningHint', N'kz', N'Қайтару аяқталғанша жоба жабық: дереккөзден жүктеу үстінен жазбауы үшін алдымен адамдар енгізген сандар белгіленеді. Бұл бірнеше минут алуы мүмкін. Бетті жабуға болады. Қайтаруды бастаған адам оны «Менің тапсырмаларым» бөлімінде тоқтата алады; онда жоба мұрағатта қалады.'),
    (N'projects.unarchiveReturn.runningReason', N'ru', N'Проект уже возвращается из архива. Дождитесь конца: ход показан выше.'),
    (N'projects.unarchiveReturn.runningReason', N'kz', N'Жоба мұрағаттан қайтарылып жатыр. Аяқталуын күтіңіз: барысы жоғарыда көрсетілген.'),
    (N'projects.unarchiveReturn.failed', N'ru', N'Проект не возвращён из архива, в нём ничего не изменилось. Причина: {error} Когда причина устранена, нажмите «Вернуть из архива» ещё раз.'),
    (N'projects.unarchiveReturn.failed', N'kz', N'Жоба мұрағаттан қайтарылмады, онда ештеңе өзгерген жоқ. Себебі: {error} Себеп жойылғаннан кейін «Мұрағаттан қайтару» түймесін қайта басыңыз.'),
    (N'projects.unarchiveReturn.stopped', N'ru', N'Возврат из архива остановлен до его конца. Проект остаётся в архиве, в нём ничего не изменилось. Чтобы открыть проект, нажмите «Вернуть из архива» ещё раз.'),
    (N'projects.unarchiveReturn.stopped', N'kz', N'Мұрағаттан қайтару аяқталмай тоқтатылды. Жоба мұрағатта қалды, онда ештеңе өзгерген жоқ. Жобаны ашу үшін «Мұрағаттан қайтару» түймесін қайта басыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PROJECTS:return-job ── кінець секції ──
