-- FX-composition-finding ── ru/kz: a month calculated with a gas composition that does not add up to 100 %
-- ⚠ kz: working translation, to be checked by the terminologist.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'inspector.issues.composition.sum', N'ru', N'Рассчитано по составу газа, сумма которого {sum} %, а не 100 %: {name}'),
    (N'inspector.issues.composition.sum', N'kz', N'Қосындысы 100 % емес, {sum} % болатын газ құрамымен есептелді: {name}'),
    (N'inspector.issues.composition.sumUnnamed', N'ru', N'Рассчитано по составу газа, сумма которого {sum} %, а не 100 %'),
    (N'inspector.issues.composition.sumUnnamed', N'kz', N'Қосындысы 100 % емес, {sum} % болатын газ құрамымен есептелді'),
    (N'inspector.issues.composition.empty', N'ru', N'Рассчитано по составу газа, в котором нет компонентов: {name}'),
    (N'inspector.issues.composition.empty', N'kz', N'Құрамдауыштары жоқ газ құрамымен есептелді: {name}'),
    (N'inspector.issues.composition.emptyUnnamed', N'ru', N'Рассчитано по составу газа, в котором нет компонентов'),
    (N'inspector.issues.composition.emptyUnnamed', N'kz', N'Құрамдауыштары жоқ газ құрамымен есептелді'),
    (N'inspector.issues.composition.more', N'ru', N'Рассчитано и по другим составам газа, сумма которых не 100 %, их не меньше {count}'),
    (N'inspector.issues.composition.more', N'kz', N'Қосындысы 100 % емес басқа газ құрамдарымен де есептелді, олардың саны кемінде {count}'),
    (N'inspector.issues.composition.correct', N'ru', N'Так было при последнем расчёте, и числа, которые используют этот состав, могут быть неверны. Исправьте его на странице «Состав газа» или попросите того, кто его ведёт, затем пересчитайте документ. Числа утверждённого периода не меняются.'),
    (N'inspector.issues.composition.correct', N'kz', N'Соңғы есептеуде солай болған, сондықтан осы құрамды пайдаланатын сандар қате болуы мүмкін. Оны «Газ құрамы» бетінде түзетіңіз немесе оны жүргізетін адамнан сұраңыз, содан кейін құжатты қайта есептеңіз. Бекітілген кезеңнің сандары өзгермейді.'),
    (N'inspector.issues.composition.ask', N'ru', N'Так было при последнем расчёте, и числа, которые используют этот состав, могут быть неверны. Составы газа вам недоступны: попросите того, кто их ведёт, исправить состав, затем пересчитайте документ. Числа утверждённого периода не меняются.'),
    (N'inspector.issues.composition.ask', N'kz', N'Соңғы есептеуде солай болған, сондықтан осы құрамды пайдаланатын сандар қате болуы мүмкін. Газ құрамдары сізге көрінбейді: оларды жүргізетін адамнан құрамды түзетуді сұраңыз, содан кейін құжатты қайта есептеңіз. Бекітілген кезеңнің сандары өзгермейді.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- FX-composition-finding ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'inspector.issues.composition.sum', N'en', N'Calculated with a gas composition that adds up to {sum} %, not 100 %: {name}', 1),
    (N'inspector.issues.composition.sumUnnamed', N'en', N'Calculated with a gas composition that adds up to {sum} %, not 100 %', 1),
    (N'inspector.issues.composition.empty', N'en', N'Calculated with a gas composition that has no components: {name}', 1),
    (N'inspector.issues.composition.emptyUnnamed', N'en', N'Calculated with a gas composition that has no components', 1),
    (N'inspector.issues.composition.more', N'en', N'Calculated with other gas compositions that do not add up to 100 %, at least {count}', 1),
    (N'inspector.issues.composition.correct', N'en', N'So it was at the last calculation, and the numbers that use this composition may be wrong. Correct it on the page "Gas composition", or ask the person who manages it, then recalculate the document. The numbers of an approved period do not change.', 1),
    (N'inspector.issues.composition.ask', N'en', N'So it was at the last calculation, and the numbers that use this composition may be wrong. You may not see gas compositions: ask the person who manages them to correct it, then recalculate the document. The numbers of an approved period do not change.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- FX-composition-finding ── end of section ──
