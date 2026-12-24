-- F5:queue-hold -- submit and approve refused while the recalculation after a version migration or a change of a source document cannot be queued (`SourceCascadePendingCheck`).
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-SUB-4221.queueFailing',       N'en', N'The sheet cannot be submitted or approved: the project was moved to another version of its template, but the recalculation of this document could not be started (failed attempts: {attempts}), so its numbers may be old. Nothing is running now; the system tries again by itself in about {minutes} min. A recalculation by hand does not remove this message. If it is still there after that attempt, tell an administrator, who finds the cause on the "Health" page.', 1),
    (N'err.ECR-SUB-4221.queueSourceFailing', N'en', N'The sheet cannot be submitted or approved: a source document of this document was changed, but the recalculation could not be started (failed attempts: {attempts}), so the numbers this document takes from it may be old. Nothing is running now; the system tries again by itself in about {minutes} min. A recalculation by hand does not remove this message. If it is still there after that attempt, tell an administrator, who finds the cause on the "Health" page.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-SUB-4221.queueFailing',       N'ru', N'Лист нельзя подать или утвердить: проект перенесён на другую версию шаблона, но пересчёт этого документа не удалось запустить (неудачных попыток: {attempts}), поэтому его числа могут быть старыми. Сейчас ничего не выполняется; система повторит попытку сама примерно через {minutes} мин. Ручной пересчёт это сообщение не снимет. Если после этой попытки оно останется, сообщите администратору: причину он найдёт на странице «Состояние системы».'),
    (N'err.ECR-SUB-4221.queueFailing',       N'kz', N'Парақты тапсыруға немесе бекітуге болмайды: жоба үлгінің басқа нұсқасына көшірілді, бірақ бұл құжатты қайта есептеуді бастау мүмкін болмады (сәтсіз әрекеттер: {attempts}), сондықтан оның сандары ескі болуы мүмкін. Қазір ештеңе орындалып жатқан жоқ; жүйе әрекетті шамамен {minutes} минуттан кейін өзі қайталайды. Қолмен қайта есептеу бұл хабарды алып тастамайды. Осы әрекеттен кейін де хабар қалса, әкімшіге хабарлаңыз: ол себебін «Жүйенің күйі» бетінен табады.'),
    (N'err.ECR-SUB-4221.queueSourceFailing', N'ru', N'Лист нельзя подать или утвердить: документ-источник этого документа изменён, но пересчёт не удалось запустить (неудачных попыток: {attempts}), поэтому числа, которые этот документ берёт из него, могут быть старыми. Сейчас ничего не выполняется; система повторит попытку сама примерно через {minutes} мин. Ручной пересчёт это сообщение не снимет. Если после этой попытки оно останется, сообщите администратору: причину он найдёт на странице «Состояние системы».'),
    (N'err.ECR-SUB-4221.queueSourceFailing', N'kz', N'Парақты тапсыруға немесе бекітуге болмайды: бұл құжаттың дереккөз құжаты өзгертілді, бірақ қайта есептеуді бастау мүмкін болмады (сәтсіз әрекеттер: {attempts}), сондықтан бұл құжат одан алатын сандар ескі болуы мүмкін. Қазір ештеңе орындалып жатқан жоқ; жүйе әрекетті шамамен {minutes} минуттан кейін өзі қайталайды. Қолмен қайта есептеу бұл хабарды алып тастамайды. Осы әрекеттен кейін де хабар қалса, әкімшіге хабарлаңыз: ол себебін «Жүйенің күйі» бетінен табады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
