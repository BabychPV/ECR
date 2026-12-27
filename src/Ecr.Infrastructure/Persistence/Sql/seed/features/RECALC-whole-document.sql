-- RECALC:whole-document ── b29 (P-1202-RECALC-FULL-DOC): «Recalculate whole document» у меню More (en) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'workflow.recalculateWholeDocument',     N'en', N'Recalculate whole document', 1),
    (N'workflow.recalculateWholeDocumentHint', N'en', N'Recalculates every sheet of the document in dependency order: a sheet that reads another sheet''s data or results is calculated after its source. For a yearly document — all open periods of the year. Approved sheets are skipped and listed.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- RECALC:whole-document ── кінець секції ──

-- RECALC:whole-document ── ru/kz ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'workflow.recalculateWholeDocument', N'ru', N'Пересчитать весь документ'),
    (N'workflow.recalculateWholeDocument', N'kz', N'Бүкіл құжатты қайта есептеу'),
    (N'workflow.recalculateWholeDocumentHint', N'ru', N'Пересчитывает все листы документа в порядке зависимостей: лист, читающий данные или результаты другого листа, считается после своего источника. Для годового документа — все открытые периоды года. Утверждённые листы пропускаются и перечисляются.'),
    (N'workflow.recalculateWholeDocumentHint', N'kz', N'Құжаттың барлық парақтарын тәуелділік ретімен қайта есептейді: басқа парақтың деректерін немесе нәтижелерін оқитын парақ өз көзінен кейін есептеледі. Жылдық құжат үшін — жылдың барлық ашық кезеңдері. Бекітілген парақтар өткізіліп, тізімделеді.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- RECALC:whole-document ── кінець секції ──

-- RECALC:whole-document ── змінені тексти наявних ключів (AC-3 підказка «Full recalculation»; AC-1 цикл називає аркуші) ──
-- Нові бази беруть нове значення з PERF-recalc-scope.sql і MS-methodology-script.sql; епілог оновлює наявні бази, лише поки
-- там стоїть САМЕ старе значення (правку адміністратора з /admin/ui-strings не затирає).
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'workflow.recalculateFullHint', N'en',
     N'Recomputes all open months of the year. The normal Recalculate recomputes only the months whose inputs changed and the month on screen.',
     N'Recalculates this sheet for all open periods of the year. The normal Recalculate recomputes only the periods whose inputs changed and the period on screen. To recalculate every sheet, use Recalculate whole document.'),
    (N'workflow.recalculateFullHint', N'ru',
     N'Пересчитывает все открытые месяцы года. Обычный пересчёт обновляет только месяцы с изменёнными входами и месяц на экране.',
     N'Пересчитывает этот лист за все открытые периоды года. Обычный пересчёт обновляет только периоды с изменёнными входами и период на экране. Чтобы пересчитать все листы, используйте «Пересчитать весь документ».'),
    (N'workflow.recalculateFullHint', N'kz',
     N'Жылдың барлық ашық айларын қайта есептейді. Қарапайым қайта есептеу тек кірістері өзгерген айларды және экрандағы айды жаңартады.',
     N'Осы парақты жылдың барлық ашық кезеңдері бойынша қайта есептейді. Қарапайым қайта есептеу тек кірістері өзгерген кезеңдерді және экрандағы кезеңді жаңартады. Барлық парақтарды қайта есептеу үшін «Бүкіл құжатты қайта есептеу» пәрменін пайдаланыңыз.'),
    (N'err.ECR-CALC-0422.scriptResultCycle', N'en',
     N'Methodology results form a cycle, so the document was not calculated.',
     N'Methodology results form a cycle between sheets {sheets}, so the document was not calculated. Nothing was written.'),
    (N'err.ECR-CALC-0422.scriptResultCycle', N'ru',
     N'Результаты методологий образуют цикл, поэтому документ не рассчитан.',
     N'Результаты методологий образуют цикл между листами {sheets}, поэтому документ не рассчитан. Ничего не записано.'),
    (N'err.ECR-CALC-0422.scriptResultCycle', N'kz',
     N'Әдістеме нәтижелері цикл құрайды, сондықтан құжат есептелмеді.',
     N'Әдістеме нәтижелері {sheets} парақтары арасында цикл құрайды, сондықтан құжат есептелмеді. Ештеңе жазылмады.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- RECALC:whole-document ── кінець секції ──
