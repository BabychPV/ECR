-- F5:source-cascade-pending ── ru/kz: подання й затвердження місяця споживача, поки його чекає каскад від зміни джерела HSE400 (D-566); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-SUB-4221.sourceCascadePending', N'ru', N'Лист пока нельзя подать или утвердить: документ-источник изменился, и пересчёт этого документа стоит в очереди или уже идёт. Пересчёт завершится сам, после этого подайте или утвердите лист снова.'),
    (N'err.ECR-SUB-4221.sourceCascadePending', N'kz', N'Парақты әзірге тапсыруға немесе бекітуге болмайды: дереккөз құжат өзгерді, осы құжатты қайта есептеу кезекте тұр немесе жүріп жатыр. Қайта есептеу өзі аяқталады, содан кейін парақты қайта тапсырыңыз немесе бекітіңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- F5:source-cascade-pending ── кінець секції ──

-- F5:source-cascade-pending ── en: відмова подання й затвердження, поки місяць чекає каскаду джерела (SourceCascadePendingCheck); ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-SUB-4221.sourceCascadePending', N'en', N'The sheet cannot be submitted or approved yet: a source document changed, and the recalculation of this document is queued or running. It ends by itself; then submit or approve again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- F5:source-cascade-pending ── кінець секції ──

-- F5:own-recalculation-pending ── ru/kz: ворота F5 тримають місяць через ВЛАСНУ живу задачу перерахунку чи формул документа (огляд b11-2 (A)), а не каскад джерела; власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-SUB-4221.ownRecalculationPending', N'ru', N'Лист пока нельзя подать или утвердить: пересчёт этого документа стоит в очереди или уже идёт. Обычные причины — правка, кнопка «Пересчитать» или изменение проекта: его окна, состояния или версии шаблона. Пересчёт завершится сам, после этого подайте или утвердите лист снова.'),
    (N'err.ECR-SUB-4221.ownRecalculationPending', N'kz', N'Парақты әзірге тапсыруға немесе бекітуге болмайды: осы құжатты қайта есептеу кезекте тұр немесе жүріп жатыр. Әдеттегі себептері — түзету, «Қайта есептеу» батырмасы немесе жобаның өзгеруі: терезесі, күйі немесе үлгі нұсқасы. Қайта есептеу өзі аяқталады, содан кейін парақты қайта тапсырыңыз немесе бекітіңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- F5:own-recalculation-pending ── кінець секції ──

-- F5:own-recalculation-pending ── en: відмова подання й затвердження, поки жива власна задача перерахунку документа (SourceCascadePendingCheck); ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-SUB-4221.ownRecalculationPending', N'en', N'The sheet cannot be submitted or approved yet: the recalculation of this document is queued or running. The usual reasons are an edit, the Recalculate button or a change of the project: its window, state or template version. It ends by itself; then submit or approve again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- F5:own-recalculation-pending ── кінець секції ──