-- FX-subject-composition ── ru/kz: a month of a calculation without a document used a gas composition that does not add up to 100 %
-- ⚠ kz: working translation, to be checked by the terminologist.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'flaring.wrongComposition.badge', N'ru', N'Состав газа не 100 %'),
    (N'flaring.wrongComposition.badge', N'kz', N'Газ құрамы 100 % емес'),
    (N'flaring.wrongComposition.correct', N'ru', N'Так было при расчёте этих чисел, поэтому они могут быть неверны. Исправьте состав на странице «Состав газа» или попросите того, кто его ведёт, затем пересчитайте период. Числа согласованного периода не меняются.'),
    (N'flaring.wrongComposition.correct', N'kz', N'Осы сандар есептелгенде солай болған, сондықтан олар қате болуы мүмкін. Құрамды «Газ құрамы» бетінде түзетіңіз немесе оны жүргізетін адамнан сұраңыз, содан кейін кезеңді қайта есептеңіз. Келісілген кезеңнің сандары өзгермейді.'),
    (N'flaring.wrongComposition.ask', N'ru', N'Так было при расчёте этих чисел, поэтому они могут быть неверны. Составы газа вам недоступны: попросите того, кто их ведёт, исправить состав, затем пересчитайте период. Числа согласованного периода не меняются.'),
    (N'flaring.wrongComposition.ask', N'kz', N'Осы сандар есептелгенде солай болған, сондықтан олар қате болуы мүмкін. Газ құрамдары сізге көрінбейді: оларды жүргізетін адамнан құрамды түзетуді сұраңыз, содан кейін кезеңді қайта есептеңіз. Келісілген кезеңнің сандары өзгермейді.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- FX-subject-composition ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'flaring.wrongComposition.badge', N'en', N'Gas composition is not 100 %', 1),
    (N'flaring.wrongComposition.correct', N'en', N'So it was when these numbers were calculated, so they may be wrong. Correct the composition on the page "Gas composition", or ask the person who manages it, then recalculate the period. The numbers of an approved period do not change.', 1),
    (N'flaring.wrongComposition.ask', N'en', N'So it was when these numbers were calculated, so they may be wrong. You may not see gas compositions: ask the person who manages them to correct it, then recalculate the period. The numbers of an approved period do not change.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- FX-subject-composition ── end of section ──
