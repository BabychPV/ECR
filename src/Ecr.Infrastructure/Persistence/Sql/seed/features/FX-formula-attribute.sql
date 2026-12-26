-- FX-formula-attribute ── ru/kz: a formula reads an attribute that its registry does not have
-- ⚠ kz: working translation, to be checked by the terminologist.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-TMPL-0422.formulaAttributeUnknown', N'ru', N'Формула {place}: в справочнике «{registry}» нет атрибута «{field}», поэтому в документах формуле нечего было бы читать. Исправьте формулу или добавьте атрибут в справочник, затем опубликуйте снова.'),
    (N'err.ECR-TMPL-0422.formulaAttributeUnknown', N'kz', N'{place} формуласы: «{registry}» анықтамалығында «{field}» атрибуты жоқ, сондықтан құжаттарда формула оқитын мән болмас еді. Формуланы түзетіңіз немесе анықтамалыққа атрибут қосыңыз, содан кейін қайта жариялаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- FX-formula-attribute ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-TMPL-0422.formulaAttributeUnknown', N'en', N'Formula {place}: registry "{registry}" has no attribute "{field}", so in documents the formula would have no value to read. Correct the formula, or add the attribute to the registry, then publish again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- FX-formula-attribute ── end of section ──
