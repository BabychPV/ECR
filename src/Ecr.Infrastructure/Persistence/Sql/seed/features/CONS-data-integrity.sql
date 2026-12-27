-- CONS:data-integrity ── ru/kz: правила цілісності розрахованих даних нічної перевірки (integ-data-integrity-invariants, людина 20.12); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'consistency.rule.CALC_DUPLICATE_CURRENT_RESULT', N'ru', N'Дубликаты текущих результатов расчёта'),
    (N'consistency.rule.CALC_CURRENT_RUN_NOT_SUCCEEDED', N'ru', N'Текущий прогон расчёта не завершился успешно'),
    (N'consistency.rule.CALC_UNMARKED_INPUT_CHANGE', N'ru', N'Входы изменились после расчёта, но результаты не помечены устаревшими'),
    (N'consistency.rule.CALC_PERIOD_MIXED_RUNS', N'ru', N'В периоде смешаны результаты разных прогонов'),
    (N'consistency.rule.CALC_ORPHAN_CURRENT_RESULT', N'ru', N'Текущие результаты удалённого документа, таблицы или строки'),
    (N'consistency.rule.CALC_DUPLICATE_SOURCE_ROW', N'ru', N'Одно событие источника записано дважды'),
    (N'consistency.rule.CALC_DUPLICATE_CURRENT_RESULT', N'kz', N'Ағымдағы есептеу нәтижелерінің қайталануы'),
    (N'consistency.rule.CALC_CURRENT_RUN_NOT_SUCCEEDED', N'kz', N'Ағымдағы есептеу іске қосылымы сәтті аяқталмаған'),
    (N'consistency.rule.CALC_UNMARKED_INPUT_CHANGE', N'kz', N'Есептеуден кейін кірістер өзгерді, бірақ нәтижелер ескірген деп белгіленбеген'),
    (N'consistency.rule.CALC_PERIOD_MIXED_RUNS', N'kz', N'Кезеңде әртүрлі іске қосылымдардың нәтижелері араласқан'),
    (N'consistency.rule.CALC_ORPHAN_CURRENT_RESULT', N'kz', N'Жойылған құжаттың, кестенің немесе жолдың ағымдағы нәтижелері'),
    (N'consistency.rule.APPROVED_MONTH_CHANGED', N'ru', N'Утверждённый период изменён после утверждения'),
    (N'consistency.rule.APPROVED_MONTH_CHANGED', N'kz', N'Бекітілген кезең бекітілгеннен кейін өзгертілген'),
    (N'consistency.finding.APPROVED_MONTH_CHANGED', N'ru', N'Документ {documentId}, период {period}: после утверждения записано изменений: {count} (первое: {detail}). Сверьте значения с утверждёнными; чтобы исправить их, верните период в работу.'),
    (N'consistency.finding.APPROVED_MONTH_CHANGED', N'kz', N'{documentId} құжаты, {period} кезеңі: бекітілгеннен кейін жазылған өзгерістер: {count} (біріншісі: {detail}). Мәндерді бекітілгендермен салыстырыңыз; түзету үшін кезеңді жұмысқа қайтарыңыз.'),
    (N'consistency.rule.CALC_DUPLICATE_SOURCE_ROW', N'kz', N'Дереккөздің бір оқиғасы екі рет жазылған'),
    (N'consistency.finding.CALC_DUPLICATE_CURRENT_RESULT', N'ru', N'Документ {documentId}, период {period}: {count} текущих результатов для одного и того же ключа ({detail}, прогон {runId}). Отчёт сложил бы это число несколько раз. Пересчитайте период и сообщите администратору.'),
    (N'consistency.finding.CALC_CURRENT_RUN_NOT_SUCCEEDED', N'ru', N'Прогон расчёта {runId} (документ {documentId}, период {period}) отмечен текущим, но не завершился успешно ({detail}). Пересчитайте период.'),
    (N'consistency.finding.CALC_UNMARKED_INPUT_CHANGE', N'ru', N'Документ {documentId}, период {period}: после расчёта {runId} строки таблицы добавлены или удалены ({count}, первая {detail}), но результаты не помечены устаревшими и не пересчитаны. Пересчитайте период.'),
    (N'consistency.finding.CALC_PERIOD_MIXED_RUNS', N'ru', N'Документ {documentId}, период {period}: текущие результаты взяты из нескольких прогонов расчёта ({detail}). Пересчитайте период.'),
    (N'consistency.finding.CALC_ORPHAN_CURRENT_RESULT', N'ru', N'Документ {documentId}, период {period}: {count} текущих результатов относятся к удалённому объекту ({detail}), прогон {runId}. Пересчитайте период; если документ удалён — сообщите администратору.'),
    (N'consistency.finding.CALC_DUPLICATE_SOURCE_ROW', N'ru', N'Субъект расчёта {subjectId}: {count} событий источника записаны дважды под разными ключами строки (первое событие {detail}). Запустите синхронизацию заново и сообщите администратору.'),
    (N'consistency.finding.CALC_DUPLICATE_CURRENT_RESULT', N'kz', N'{documentId} құжаты, {period} кезеңі: бір кілт үшін {count} ағымдағы нәтиже ({detail}, {runId} іске қосылымы). Есеп бұл санды бірнеше рет қосар еді. Кезеңді қайта есептеп, әкімшіге хабарлаңыз.'),
    (N'consistency.finding.CALC_CURRENT_RUN_NOT_SUCCEEDED', N'kz', N'{runId} есептеу іске қосылымы ({documentId} құжаты, {period} кезеңі) ағымдағы деп белгіленген, бірақ сәтті аяқталмаған ({detail}). Кезеңді қайта есептеңіз.'),
    (N'consistency.finding.CALC_UNMARKED_INPUT_CHANGE', N'kz', N'{documentId} құжаты, {period} кезеңі: {runId} есептеуінен кейін кесте жолдары қосылды немесе жойылды ({count}, біріншісі {detail}), бірақ нәтижелер ескірген деп белгіленбеген және қайта есептелмеген. Кезеңді қайта есептеңіз.'),
    (N'consistency.finding.CALC_PERIOD_MIXED_RUNS', N'kz', N'{documentId} құжаты, {period} кезеңі: ағымдағы нәтижелер бірнеше есептеу іске қосылымынан алынған ({detail}). Кезеңді қайта есептеңіз.'),
    (N'consistency.finding.CALC_ORPHAN_CURRENT_RESULT', N'kz', N'{documentId} құжаты, {period} кезеңі: {count} ағымдағы нәтиже жойылған нысанға қатысты ({detail}), {runId} іске қосылымы. Кезеңді қайта есептеңіз; құжат жойылған болса, әкімшіге хабарлаңыз.'),
    (N'consistency.finding.CALC_DUPLICATE_SOURCE_ROW', N'kz', N'{subjectId} есептеу субъектісі: дереккөздің {count} оқиғасы әртүрлі жол кілттерімен екі рет жазылған (бірінші оқиға {detail}). Синхрондауды қайта іске қосып, әкімшіге хабарлаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CONS:data-integrity ── кінець секції ──

-- CONS:data-integrity ── en (область 1 — адмінський екран /admin/consistency-issues); ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'consistency.rule.CALC_DUPLICATE_CURRENT_RESULT', N'en', N'Duplicate current calculation results', 1),
    (N'consistency.rule.CALC_CURRENT_RUN_NOT_SUCCEEDED', N'en', N'Current calculation run did not finish successfully', 1),
    (N'consistency.rule.CALC_UNMARKED_INPUT_CHANGE', N'en', N'Inputs changed after the calculation, results not marked out of date', 1),
    (N'consistency.rule.CALC_PERIOD_MIXED_RUNS', N'en', N'A period mixes results of different runs', 1),
    (N'consistency.rule.CALC_ORPHAN_CURRENT_RESULT', N'en', N'Current results of a deleted document, table or row', 1),
    (N'consistency.rule.APPROVED_MONTH_CHANGED', N'en', N'Approved period changed after its approval', 1),
    (N'consistency.finding.APPROVED_MONTH_CHANGED', N'en', N'Document {documentId}, period {period}: {count} changes were written after the approval (first: {detail}). Compare the values with the approved ones; to correct them, return the period to work.', 1),
    (N'consistency.rule.CALC_DUPLICATE_SOURCE_ROW', N'en', N'One source event stored twice', 1),
    (N'consistency.finding.CALC_DUPLICATE_CURRENT_RESULT', N'en', N'Document {documentId}, period {period}: {count} current results for the same key ({detail}, run {runId}). A report would add this number more than once. Recalculate the period and tell the administrator.', 1),
    (N'consistency.finding.CALC_CURRENT_RUN_NOT_SUCCEEDED', N'en', N'Calculation run {runId} (document {documentId}, period {period}) is marked current but did not finish successfully ({detail}). Recalculate the period.', 1),
    (N'consistency.finding.CALC_UNMARKED_INPUT_CHANGE', N'en', N'Document {documentId}, period {period}: after calculation {runId}, table rows were added or deleted ({count}, first {detail}), but the results are neither marked out of date nor recalculated. Recalculate the period.', 1),
    (N'consistency.finding.CALC_PERIOD_MIXED_RUNS', N'en', N'Document {documentId}, period {period}: the current results come from more than one calculation run ({detail}). Recalculate the period.', 1),
    (N'consistency.finding.CALC_ORPHAN_CURRENT_RESULT', N'en', N'Document {documentId}, period {period}: {count} current results belong to a deleted object ({detail}), run {runId}. Recalculate the period; if the document was deleted, tell the administrator.', 1),
    (N'consistency.finding.CALC_DUPLICATE_SOURCE_ROW', N'en', N'Calculation subject {subjectId}: {count} source events are stored twice under different row keys (first event {detail}). Run the synchronisation again and tell the administrator.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CONS:data-integrity ── кінець секції ──
