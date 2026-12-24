-- CALC:recalc-not-queued ── ru/kz integ-recalc-self-heal: a stored recalculation that cannot be read holds submit and approve for a limited time ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-SUB-4221.recalculationNotQueued', N'ru', N'Лист пока нельзя подать или утвердить: сохранённый пересчёт этого проекта (запись {intentId}) не читается, и неизвестно, каких документов он касается. Нажмите «Пересчитать» для всего документа или попросите того, у кого есть это право, и сообщите администратору номер записи. Подать или утвердить лист можно будет не позже чем через {minutes} мин.'),
    (N'err.ECR-SUB-4221.recalculationNotQueued', N'kz', N'Парақты әзірге тапсыруға немесе бекітуге болмайды: осы жобаның сақталған қайта есептеуі ({intentId} жазбасы) оқылмайды, оның қай құжаттарға қатысты екені белгісіз. Бүкіл құжатқа «Қайта есептеу» батырмасын басыңыз немесе мұндай құқығы бар адамнан сұраңыз және әкімшіге жазба нөмірін хабарлаңыз. Парақты {minutes} минуттан кешіктірмей тапсыруға немесе бекітуге болады.'),
    (N'err.ECR-SUB-4221.recalculationOverdue', N'ru', N'Числа этого документа могут быть старыми: сохранённый пересчёт проекта (запись {intentId}) уже {minutes} мин. не читается, и неизвестно, каких документов он касается.'),
    (N'err.ECR-SUB-4221.recalculationOverdue', N'kz', N'Бұл құжаттың сандары ескі болуы мүмкін: жобаның сақталған қайта есептеуі ({intentId} жазбасы) {minutes} минуттан бері оқылмайды, оның қай құжаттарға қатысты екені белгісіз.'),
    (N'inspector.issues.why.gateOverdue', N'ru', N'Подать лист можно, но сначала нажмите «Пересчитать» для всего документа. Предупреждение останется, пока администратор не разберётся с записью: сообщите ему её номер.'),
    (N'inspector.issues.why.gateOverdue', N'kz', N'Парақты тапсыруға болады, бірақ алдымен бүкіл құжатқа «Қайта есептеу» батырмасын басыңыз. Ескерту әкімші жазбаны тексергенше қалады: оған жазба нөмірін хабарлаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALC:recalc-not-queued ── кінець секції ──

-- CALC:recalc-not-queued ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-SUB-4221.recalculationNotQueued', N'en', N'The sheet cannot be submitted or approved yet: a stored recalculation of this project (record {intentId}) cannot be read, so it is not known which documents it concerns. Press Recalculate for the whole document, or ask someone who may, and tell the administrator the number of the record. The sheet can be submitted or approved in {minutes} min at the latest.', 1),
    (N'err.ECR-SUB-4221.recalculationOverdue', N'en', N'The numbers of this document may be old: a stored recalculation of the project (record {intentId}) has not been readable for {minutes} min, so it is not known which documents it concerns.', 1),
    (N'inspector.issues.why.gateOverdue', N'en', N'The sheet can be submitted, but press Recalculate for the whole document first. The warning stays until the administrator has dealt with the record: tell them its number.', 1)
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
