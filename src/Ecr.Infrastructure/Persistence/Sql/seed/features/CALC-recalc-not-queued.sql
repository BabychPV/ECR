-- CALC:recalc-not-queued ── ru/kz integ-recalc-self-heal: a stored recalculation that is not queued yet holds submit and approve for a limited time ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-SUB-4221.recalculationNotQueued', N'ru', N'Лист пока нельзя подать или утвердить: документ нужно пересчитать, но пересчёт ещё не поставлен в очередь. Система сделает это сама, обычно в течение минуты. Ожидание продлится не дольше {minutes} мин., после этого подайте или утвердите лист снова.'),
    (N'err.ECR-SUB-4221.recalculationNotQueued', N'kz', N'Парақты әзірге тапсыруға немесе бекітуге болмайды: құжатты қайта есептеу керек, бірақ қайта есептеу әлі кезекке қойылмаған. Жүйе мұны өзі жасайды, әдетте бір минут ішінде. Күту {minutes} минуттан аспайды, содан кейін парақты қайта тапсырыңыз немесе бекітіңіз.'),
    (N'err.ECR-SUB-4221.recalculationNotQueuedRecalculate', N'ru', N'Лист пока нельзя подать или утвердить: документ изменился, и его числа нужно пересчитать, но пересчёт ещё не поставлен в очередь. Система продолжает попытки сама, обычно это занимает минуту. Чтобы не ждать, нажмите «Пересчитать» для всего документа или попросите того, у кого есть это право, и после пересчёта подайте или утвердите лист снова.'),
    (N'err.ECR-SUB-4221.recalculationNotQueuedRecalculate', N'kz', N'Парақты әзірге тапсыруға немесе бекітуге болмайды: құжат өзгерді, оның сандарын қайта есептеу керек, бірақ қайта есептеу әлі кезекке қойылмаған. Жүйе әрекетті өзі қайталайды, әдетте бұл бір минут алады. Күтпеу үшін бүкіл құжатқа «Қайта есептеу» батырмасын басыңыз немесе мұндай құқығы бар адамнан сұраңыз, есептелгеннен кейін парақты қайта тапсырыңыз немесе бекітіңіз.'),
    (N'err.ECR-SUB-4221.recalculationNotQueuedSource', N'ru', N'Лист пока нельзя подать или утвердить: документ-источник, из которого он берёт числа, изменился, а его пересчёт ещё не поставлен в очередь. Система продолжает попытки сама, обычно это занимает минуту; потом подайте или утвердите лист снова. Если отказ не исчезает, сообщите администратору.'),
    (N'err.ECR-SUB-4221.recalculationNotQueuedSource', N'kz', N'Парақты әзірге тапсыруға немесе бекітуге болмайды: ол сандар алатын дереккөз құжат өзгерді, ал оны қайта есептеу әлі кезекке қойылмаған. Жүйе әрекетті өзі қайталайды, әдетте бұл бір минут алады; содан кейін парақты қайта тапсырыңыз немесе бекітіңіз. Бас тарту жоғалмаса, әкімшіге хабарлаңыз.'),
    (N'err.ECR-SUB-4221.recalculationOverdue', N'ru', N'Пересчёт этого документа всё ещё ждёт, уже {minutes} мин.: он пока не поставлен в очередь. Система сделает это сама, а до тех пор числа могут быть старыми.'),
    (N'err.ECR-SUB-4221.recalculationOverdue', N'kz', N'Бұл құжатты қайта есептеу {minutes} минуттан бері әлі күтіп тұр: ол әзірге кезекке қойылмаған. Жүйе мұны өзі жасайды, оған дейін сандар ескі болуы мүмкін.'),
    (N'inspector.issues.why.gateOverdue', N'ru', N'Подать лист можно, но сначала нажмите «Пересчитать» или подождите. Если предупреждение не исчезает, сообщите администратору.'),
    (N'inspector.issues.why.gateOverdue', N'kz', N'Парақты тапсыруға болады, бірақ алдымен «Қайта есептеу» батырмасын басыңыз немесе күтіңіз. Ескерту жоғалмаса, әкімшіге хабарлаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALC:recalc-not-queued ── кінець секції ──

-- CALC:recalc-not-queued ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-SUB-4221.recalculationNotQueued', N'en', N'The sheet cannot be submitted or approved yet: the document must be recalculated, but the recalculation is not in the queue yet. The system puts it there by itself, usually within a minute. The wait is at most {minutes} min; then submit or approve again.', 1),
    (N'err.ECR-SUB-4221.recalculationNotQueuedRecalculate', N'en', N'The sheet cannot be submitted or approved yet: the document changed and its numbers must be recalculated, but the recalculation is not in the queue yet. The system keeps trying by itself, usually this takes a minute. To go on without waiting, press Recalculate for the whole document, or ask someone who may, and submit or approve again after it.', 1),
    (N'err.ECR-SUB-4221.recalculationNotQueuedSource', N'en', N'The sheet cannot be submitted or approved yet: a source document it takes numbers from changed, and the recalculation of that document is not in the queue yet. The system keeps trying by itself, usually this takes a minute; then submit or approve again. If the refusal does not go away, tell the administrator.', 1),
    (N'err.ECR-SUB-4221.recalculationOverdue', N'en', N'The recalculation of this document is still waiting, for {minutes} min now: it is not in the queue yet. The system puts it there by itself; until then the numbers may be old.', 1),
    (N'inspector.issues.why.gateOverdue', N'en', N'The sheet can be submitted, but press Recalculate first, or wait. If the warning does not go away, tell the administrator.', 1)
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
