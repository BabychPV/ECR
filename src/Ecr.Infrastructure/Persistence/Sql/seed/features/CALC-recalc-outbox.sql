-- CALC:recalc-outbox ── ru/kz integ-recalc-self-heal: what a delayed recalculation did not do as asked, and a publish that queues later ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.registryImpactDoneWithoutApproved', N'ru', N'Утверждённые зависимые месяцы не пересчитаны: после подтверждения изменились утверждения или прошло слишком много времени. Если это всё ещё нужно, откройте лист-источник и подтвердите пересчёт утверждённых заново. Остальные: поставлено {queued}, пропущено {skipped}.'),
    (N'jobs.registryImpactDoneWithoutApproved', N'kz', N'Бекітілген тәуелді айлар қайта есептелмеді: растаудан кейін бекітулер өзгерді немесе тым көп уақыт өтті. Бұл әлі қажет болса, дереккөз парағын ашып, бекітілгендерді қайта есептеуді қайтадан растаңыз. Қалғандары: қойылды {queued}, өткізілді {skipped}.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALC:recalc-outbox ── кінець секції ──

-- CALC:recalc-outbox ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.registryImpactDoneWithoutApproved', N'en', N'The approved dependent months were not recalculated: approvals changed after the confirmation, or too much time passed. If it is still needed, open the source sheet and confirm the recalculation of the approved months again. The others: queued {queued}, skipped {skipped}.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALC:recalc-outbox ── кінець секції ──
