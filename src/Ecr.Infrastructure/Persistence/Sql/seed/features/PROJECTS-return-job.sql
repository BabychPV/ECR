-- PROJECTS:return-job ── H14: the long return of a project from the archive is a job; its progress, its end and what to do next ──
-- {done}/{total} - parts of the work, not months: a month may be one the reader has no right to. {error} - the reason, already in the
-- language of the reader.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.kind.unarchiveProject', N'en', N'Return of a project from the archive', 1),
    (N'jobs.unarchiveChecking', N'en', N'Checking the project', 1),
    (N'jobs.unarchiveMarking', N'en', N'Keeping the numbers people typed: {done} of {total} parts done', 1),
    (N'projects.lifecycle.notReadAgain', N'en', N'This page could not be read again, so it may show the state before your last action. The action itself is not affected.', 1),
    (N'projects.unarchiveReturn.started', N'en', N'The return from the archive has started. This page shows its progress.', 1),
    (N'projects.unarchiveReturn.running', N'en', N'The project is being returned from the archive', 1),
    (N'projects.unarchiveReturn.runningHint', N'en', N'The project stays closed until the end: first the numbers people typed are marked, so that a load from the source does not write over them. It can take several minutes. You may leave this page. Whoever started the return can stop it here, and so can somebody with the right to manage background jobs; then the project stays in the archive.', 1),
    (N'projects.unarchiveReturn.runningReason', N'en', N'The project is already being returned from the archive. Wait until it ends: the progress is above.', 1),
    (N'projects.unarchiveReturn.failed', N'en', N'The project was not returned from the archive and nothing in it has changed. Reason: {error} When the reason is removed, press Return from archive again.', 1),
    (N'projects.unarchiveReturn.stopped', N'en', N'The return from the archive was stopped before its end. The project is still in the archive and nothing in it has changed. To open it, press Return from archive again.', 1),
    (N'projects.unarchiveReturn.stop', N'en', N'Stop the return', 1),
    (N'projects.unarchiveReturn.stopping', N'en', N'Stopping the return', 1),
    (N'projects.unarchiveReturn.stopTitle', N'en', N'Stop the return of project {code} from the archive?', 1),
    (N'projects.unarchiveReturn.stopText', N'en', N'The project stays in the archive. Nothing is lost: the work done so far is taken back and the data of the project do not change. You can press Return from archive again at any time. If the return ends before it can be stopped, the project is open.', 1),
    (N'err.ECR-AUTH-0403.unarchiveStarterLostRight', N'en', N'The person who started the return no longer has the right to return this project from the archive. Somebody who has it can press Return from archive again.', 1),
    (N'err.ECR-PRD-0409.unarchiveRunning', N'en', N'Another return of this project from the archive has not ended yet. Wait a minute and open the page of the project again: it shows how the return goes.', 1),
    (N'err.ECR-JOB-0409.unarchiveStoppedBefore', N'en', N'Another return of this project, which this one waited for, was stopped or failed. So this one did nothing. If the project is still needed, return it from the archive again on its page.', 1)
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
    (N'projects.lifecycle.notReadAgain', N'ru', N'Эту страницу не удалось прочитать заново, поэтому на ней может быть состояние до вашего последнего действия. На само действие это не влияет.'),
    (N'projects.lifecycle.notReadAgain', N'kz', N'Бұл бетті қайта оқу мүмкін болмады, сондықтан онда соңғы әрекетіңізге дейінгі күй көрсетілуі мүмкін. Әрекеттің өзіне бұл әсер етпейді.'),
    (N'projects.unarchiveReturn.started', N'ru', N'Возврат из архива начат. Ход виден на этой странице.'),
    (N'projects.unarchiveReturn.started', N'kz', N'Мұрағаттан қайтару басталды. Барысы осы бетте көрінеді.'),
    (N'projects.unarchiveReturn.running', N'ru', N'Проект возвращается из архива'),
    (N'projects.unarchiveReturn.running', N'kz', N'Жоба мұрағаттан қайтарылуда'),
    (N'projects.unarchiveReturn.runningHint', N'ru', N'До конца возврата проект закрыт: сначала отмечаются числа, введённые людьми, чтобы загрузка из источника их не перезаписала. Это может занять несколько минут. Страницу можно закрыть. Остановить возврат на этой странице может тот, кто его начал, или тот, у кого есть право управлять фоновыми задачами; тогда проект останется в архиве.'),
    (N'projects.unarchiveReturn.runningHint', N'kz', N'Қайтару аяқталғанша жоба жабық: дереккөзден жүктеу үстінен жазбауы үшін алдымен адамдар енгізген сандар белгіленеді. Бұл бірнеше минут алуы мүмкін. Бетті жабуға болады. Қайтаруды осы бетте оны бастаған адам немесе фондық тапсырмаларды басқару құқығы бар адам тоқтата алады; онда жоба мұрағатта қалады.'),
    (N'projects.unarchiveReturn.runningReason', N'ru', N'Проект уже возвращается из архива. Дождитесь конца: ход показан выше.'),
    (N'projects.unarchiveReturn.runningReason', N'kz', N'Жоба мұрағаттан қайтарылып жатыр. Аяқталуын күтіңіз: барысы жоғарыда көрсетілген.'),
    (N'projects.unarchiveReturn.failed', N'ru', N'Проект не возвращён из архива, в нём ничего не изменилось. Причина: {error} Когда причина устранена, нажмите «Вернуть из архива» ещё раз.'),
    (N'projects.unarchiveReturn.failed', N'kz', N'Жоба мұрағаттан қайтарылмады, онда ештеңе өзгерген жоқ. Себебі: {error} Себеп жойылғаннан кейін «Мұрағаттан қайтару» түймесін қайта басыңыз.'),
    (N'projects.unarchiveReturn.stopped', N'ru', N'Возврат из архива остановлен до его конца. Проект остаётся в архиве, в нём ничего не изменилось. Чтобы открыть проект, нажмите «Вернуть из архива» ещё раз.'),
    (N'projects.unarchiveReturn.stopped', N'kz', N'Мұрағаттан қайтару аяқталмай тоқтатылды. Жоба мұрағатта қалды, онда ештеңе өзгерген жоқ. Жобаны ашу үшін «Мұрағаттан қайтару» түймесін қайта басыңыз.'),
    (N'projects.unarchiveReturn.stop', N'ru', N'Остановить возврат'),
    (N'projects.unarchiveReturn.stop', N'kz', N'Қайтаруды тоқтату'),
    (N'projects.unarchiveReturn.stopping', N'ru', N'Возврат останавливается'),
    (N'projects.unarchiveReturn.stopping', N'kz', N'Қайтару тоқтатылуда'),
    (N'projects.unarchiveReturn.stopTitle', N'ru', N'Остановить возврат проекта {code} из архива?'),
    (N'projects.unarchiveReturn.stopTitle', N'kz', N'{code} жобасын мұрағаттан қайтаруды тоқтату керек пе?'),
    (N'projects.unarchiveReturn.stopText', N'ru', N'Проект останется в архиве. Ничего не потеряется: сделанное до этого отменится, данные проекта не изменятся. Нажать «Вернуть из архива» снова можно в любое время. Если возврат закончится раньше, чем его удастся остановить, проект будет открыт.'),
    (N'projects.unarchiveReturn.stopText', N'kz', N'Жоба мұрағатта қалады. Ештеңе жоғалмайды: осы уақытқа дейін істелгені кері қайтарылады, жоба деректері өзгермейді. «Мұрағаттан қайтару» түймесін кез келген уақытта қайта басуға болады. Қайтару тоқтатылғанға дейін аяқталса, жоба ашық болады.'),
    (N'err.ECR-AUTH-0403.unarchiveStarterLostRight', N'ru', N'У того, кто начал возврат, больше нет права возвращать этот проект из архива. Нажать «Вернуть из архива» ещё раз может тот, у кого это право есть.'),
    (N'err.ECR-AUTH-0403.unarchiveStarterLostRight', N'kz', N'Қайтаруды бастаған адамның бұл жобаны мұрағаттан қайтаруға құқығы енді жоқ. «Мұрағаттан қайтару» түймесін осы құқығы бар адам қайта баса алады.'),
    (N'err.ECR-PRD-0409.unarchiveRunning', N'ru', N'Другой возврат этого проекта из архива ещё не закончился. Подождите минуту и откройте страницу проекта снова: она покажет ход возврата.'),
    (N'err.ECR-PRD-0409.unarchiveRunning', N'kz', N'Бұл жобаны мұрағаттан басқа қайтару әлі аяқталған жоқ. Бір минут күтіп, жоба бетін қайта ашыңыз: ол қайтару барысын көрсетеді.'),
    (N'err.ECR-JOB-0409.unarchiveStoppedBefore', N'ru', N'Другой возврат этого проекта, которого ждал этот, был остановлен или не удался. Поэтому этот ничего не сделал. Если проект всё ещё нужен, верните его из архива снова на его странице.'),
    (N'err.ECR-JOB-0409.unarchiveStoppedBefore', N'kz', N'Осы қайтару күткен бұл жобаның басқа қайтаруы тоқтатылды немесе сәтсіз аяқталды. Сондықтан бұл қайтару ештеңе істеген жоқ. Жоба әлі қажет болса, оны өз бетінде мұрағаттан қайта қайтарыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PROJECTS:return-job ── кінець секції ──
