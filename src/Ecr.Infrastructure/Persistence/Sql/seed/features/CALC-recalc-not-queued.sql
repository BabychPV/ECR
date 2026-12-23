-- CALC:recalc-not-queued ── ru/kz integ-recalc-self-heal: a stored recalculation that is not queued yet holds submit and approve for a limited time ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-SUB-4221.recalculationNotQueued', N'ru', N'Лист пока нельзя подать или утвердить: документ нужно пересчитать, но пересчёт ещё не удалось поставить в очередь. Система повторяет это сама, обычно хватает минуты. Ожидание продлится не дольше {minutes} мин., после этого подайте или утвердите лист снова.'),
    (N'err.ECR-SUB-4221.recalculationNotQueued', N'kz', N'Парақты әзірге тапсыруға немесе бекітуге болмайды: құжатты қайта есептеу керек, бірақ қайта есептеуді әлі кезекке қою мүмкін болмады. Жүйе мұны өзі қайталайды, әдетте бір минут жеткілікті. Күту {minutes} минуттан аспайды, содан кейін парақты қайта тапсырыңыз немесе бекітіңіз.'),
    (N'err.ECR-SUB-4221.recalculationOverdue', N'ru', N'Пересчёт этого документа ждёт уже {minutes} мин.: его не удаётся поставить в очередь. Система продолжает попытки сама, а до тех пор числа могут быть старыми.'),
    (N'err.ECR-SUB-4221.recalculationOverdue', N'kz', N'Бұл құжатты қайта есептеу {minutes} минуттан бері күтіп тұр: оны кезекке қою мүмкін болмай жатыр. Жүйе әрекетті өзі қайталайды, оған дейін сандар ескі болуы мүмкін.'),
    (N'inspector.issues.why.gateOverdue', N'ru', N'Подать лист можно, но сначала нажмите «Пересчитать». Если и это не удаётся, сообщите администратору.'),
    (N'inspector.issues.why.gateOverdue', N'kz', N'Парақты тапсыруға болады, бірақ алдымен «Қайта есептеу» батырмасын басыңыз. Бұл да сәтсіз болса, әкімшіге хабарлаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALC:recalc-not-queued ── кінець секції ──

-- CALC:recalc-not-queued ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-SUB-4221.recalculationNotQueued', N'en', N'The sheet cannot be submitted or approved yet: the document must be recalculated, but the recalculation could not be put in the queue so far. The system tries again by itself, usually a minute is enough. The wait is at most {minutes} min; then submit or approve again.', 1),
    (N'err.ECR-SUB-4221.recalculationOverdue', N'en', N'The recalculation of this document has been waiting for {minutes} min: it could not be put in the queue. The system keeps trying by itself; until then the numbers may be old.', 1),
    (N'inspector.issues.why.gateOverdue', N'en', N'The sheet can be submitted, but press Recalculate first. If that fails too, tell the administrator.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALC:recalc-not-queued ── кінець секції ──

-- CALC:recalc-not-queued ── changed text of an existing key: a wait has no promised length ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'err.ECR-SUB-4221.sourceCascadePending', N'en', N'The sheet cannot be submitted or approved: recalculation after a change of the source is in progress — try again in a minute.', N'The sheet cannot be submitted or approved yet: a source document changed, and the recalculation of this document is queued or running. It ends by itself; then submit or approve again.'),
    (N'err.ECR-SUB-4221.sourceCascadePending', N'ru', N'Лист нельзя подать или утвердить: идёт пересчёт после изменения источника — попробуйте через минуту.', N'Лист пока нельзя подать или утвердить: документ-источник изменился, и пересчёт этого документа стоит в очереди или уже идёт. Пересчёт завершится сам, после этого подайте или утвердите лист снова.'),
    (N'err.ECR-SUB-4221.sourceCascadePending', N'kz', N'Парақты тапсыруға немесе бекітуге болмайды: дереккөз өзгергеннен кейін қайта есептеу жүріп жатыр — бір минуттан соң қайталап көріңіз.', N'Парақты әзірге тапсыруға немесе бекітуге болмайды: дереккөз құжат өзгерді, осы құжатты қайта есептеу кезекте тұр немесе жүріп жатыр. Қайта есептеу өзі аяқталады, содан кейін парақты қайта тапсырыңыз немесе бекітіңіз.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- CALC:recalc-not-queued ── кінець секції ──
