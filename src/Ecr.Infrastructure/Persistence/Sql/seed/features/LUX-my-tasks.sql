-- LUX:tasks ── ru/kz: «My tasks» — «Succeeded with issues», «Open issues», дозволи, що закінчуються (AC-5/6/22) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'status.job.SucceededWithIssues', N'ru', N'Успешно, с проблемами'),
    (N'status.job.SucceededWithIssues', N'kz', N'Сәтті, ақаулармен'),
    (N'jobs.openIssues', N'ru', N'Открыть замечания'),
    (N'jobs.openIssues', N'kz', N'Ескертулерді ашу'),
    (N'myTasks.permits.title', N'ru', N'Разрешения скоро заканчиваются'),
    (N'myTasks.permits.title', N'kz', N'Мерзімі жақында бітетін рұқсаттар')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- LUX:tasks ── кінець секції ──
-- LUX:tasks ── en: «My tasks» — «Succeeded with issues», «Open issues», дозволи, що закінчуються; ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'status.job.SucceededWithIssues', N'en', N'Succeeded with issues', 1),
    (N'jobs.openIssues', N'en', N'Open issues', 1),
    (N'myTasks.permits.title', N'en', N'Permits ending soon', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- LUX:tasks ── кінець секції ──
-- LUX:tasks ── змінені тексти: підсумки перерахунку без номерів рядків (вони повторюються між таблицями, AC-6) і з посиланням на Issues сторінки документа замість банерів над таблицею (AC-8) ──
-- Нове значення вже стоїть у порціях CI-calculation-missing-inputs-ui.sql, COLL-l4norule.sql, COLL-l26rowreject.sql; епілог оновлює, лише поки в базі старе (випущене) значення.
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'jobs.recalcMissingInputs',
     N'ru',
     N'Правило методологии подошло, но формулам не хватает исходных данных, строк: {count} (номера: {rows}). Эти строки не рассчитаны, остальные рассчитаны; ячейки для заполнения указаны над таблицей документа.',
     N'Правило методологии подошло, но формулам не хватает исходных данных, строк: {count}. Эти строки не рассчитаны, остальные рассчитаны; ячейки для заполнения — в разделе «Замечания» на странице документа.'),
    (N'jobs.recalcMissingInputs',
     N'kz',
     N'Әдістеме ережесі сәйкес келді, бірақ формулаларға бастапқы деректер жетпейді, жолдар: {count} (нөмірлері: {rows}). Бұл жолдар есептелмеді, қалғандары есептелді; толтырылатын ұяшықтар құжат кестесінің үстінде көрсетілген.',
     N'Әдістеме ережесі сәйкес келді, бірақ формулаларға бастапқы деректер жетпейді, жолдар: {count}. Бұл жолдар есептелмеді, қалғандары есептелді; толтырылатын ұяшықтар — құжат бетіндегі «Ескертулер» бөлімінде.'),
    (N'jobs.recalcMissingInputs',
     N'en',
     N'A methodology rule matched {count} row(s) (rows: {rows}), but the formulas lack input data. These rows were not calculated; the other rows were. The cells to fill are listed above the document table.',
     N'A methodology rule matched {count} row(s), but the formulas lack input data. These rows were not calculated; the other rows were. The cells to fill are listed in Issues on the document page.'),
    (N'jobs.recalcNoMatchingRule',
     N'ru',
     N'Нет подходящего правила для строк: {count} (номера: {rows}). Эти строки не рассчитаны, остальные рассчитаны.',
     N'Нет подходящего правила для строк: {count}. Эти строки не рассчитаны, остальные рассчитаны; список — в разделе «Замечания» на странице документа.'),
    (N'jobs.recalcNoMatchingRule',
     N'kz',
     N'{count} жол үшін сәйкес ереже жоқ (нөмірлері: {rows}). Бұл жолдар есептелмеді, қалғандары есептелді.',
     N'{count} жол үшін сәйкес ереже жоқ. Бұл жолдар есептелмеді, қалғандары есептелді; тізім — құжат бетіндегі «Ескертулер» бөлімінде.'),
    (N'jobs.recalcNoMatchingRule',
     N'en',
     N'No matching rule for {count} row(s) (rows: {rows}). These rows were not calculated; the other rows were.',
     N'No matching rule for {count} row(s). These rows were not calculated; the other rows were. The rows are listed in Issues on the document page.'),
    (N'jobs.recalcCategoryRuleRejected',
     N'ru',
     N'Правило категории отклонило строки: {count} (номера: {rows}): ключ категории для них не получен. Эти строки не рассчитаны, остальные рассчитаны.',
     N'Правило категории отклонило строки: {count}; ключ категории для них не получен. Эти строки не рассчитаны, остальные рассчитаны; список — в разделе «Замечания» на странице документа.'),
    (N'jobs.recalcCategoryRuleRejected',
     N'kz',
     N'Санат ережесі {count} жолды қабылдамады (нөмірлері: {rows}): олар үшін санат кілті алынбады. Бұл жолдар есептелмеді, қалғандары есептелді.',
     N'Санат ережесі {count} жолды қабылдамады: олар үшін санат кілті алынбады. Бұл жолдар есептелмеді, қалғандары есептелді; тізім — құжат бетіндегі «Ескертулер» бөлімінде.'),
    (N'jobs.recalcCategoryRuleRejected',
     N'en',
     N'The category rule rejected {count} row(s) (rows: {rows}): it gave no category key for them. These rows were not calculated; the other rows were.',
     N'The category rule rejected {count} row(s): it gave no category key for them. These rows were not calculated; the other rows were. The rows are listed in Issues on the document page.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- LUX:tasks ── кінець змінених текстів ──
