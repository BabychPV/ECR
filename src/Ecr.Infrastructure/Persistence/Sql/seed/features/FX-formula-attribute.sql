-- FX-formula-attribute ── ru/kz: a formula reads an attribute that its registry does not have
-- ⚠ kz: working translation, to be checked by the terminologist.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-TMPL-0422.formulaAttributeNoReference', N'ru', N'{place}: атрибут «{field}» справочника «{registry}» не является ссылкой, поэтому за ним нечего прочитать. Уберите продолжение пути или возьмите атрибут, который ссылается на другой справочник, затем опубликуйте снова.'),
    (N'err.ECR-TMPL-0422.formulaAttributeNoReference', N'kz', N'{place}: «{registry}» анықтамалығының «{field}» атрибуты сілтеме емес, сондықтан оның артынан ештеңе оқылмайды. Жолдың жалғасын алып тастаңыз немесе басқа анықтамалыққа сілтейтін атрибутты алыңыз, содан кейін қайта жариялаңыз.'),
    (N'err.ECR-TMPL-0422.formulaAttributeNoReferenceHidden', N'ru', N'{place}: атрибут «{field}» не является ссылкой, поэтому за ним нечего прочитать. Уберите продолжение пути или спросите у того, кто ведёт справочник, какой атрибут является ссылкой, затем опубликуйте снова.'),
    (N'err.ECR-TMPL-0422.formulaAttributeNoReferenceHidden', N'kz', N'{place}: «{field}» атрибуты сілтеме емес, сондықтан оның артынан ештеңе оқылмайды. Жолдың жалғасын алып тастаңыз немесе анықтамалықты жүргізетін адамнан қай атрибут сілтеме екенін сұраңыз, содан кейін қайта жариялаңыз.'),
    (N'err.ECR-TMPL-0422.formulaAttributeUnknownHidden', N'ru', N'{place}: в справочнике, на который ведёт ссылка, нет атрибута «{field}», поэтому в документах его значения не было бы. Исправьте выражение или попросите того, кто ведёт справочник, добавить атрибут, затем опубликуйте снова.'),
    (N'err.ECR-TMPL-0422.formulaAttributeUnknownHidden', N'kz', N'{place}: сілтеме апаратын анықтамалықта «{field}» атрибуты жоқ, сондықтан құжаттарда оқылатын мән болмас еді. Өрнекті түзетіңіз немесе анықтамалықты жүргізетін адамнан атрибут қосуды сұраңыз, содан кейін қайта жариялаңыз.'),
    (N'err.ECR-TMPL-0422.formulaAttributeUnknown', N'ru', N'{place}: в справочнике «{registry}» нет атрибута «{field}», поэтому в документах его значения не было бы. Исправьте выражение или добавьте атрибут в справочник, затем опубликуйте снова.'),
    (N'err.ECR-TMPL-0422.formulaAttributeUnknown', N'kz', N'{place}: «{registry}» анықтамалығында «{field}» атрибуты жоқ, сондықтан құжаттарда оқылатын мән болмас еді. Өрнекті түзетіңіз немесе анықтамалыққа атрибут қосыңыз, содан кейін қайта жариялаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- FX-formula-attribute ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-TMPL-0422.formulaAttributeNoReference', N'en', N'{place}: attribute "{field}" of registry "{registry}" is not a reference, so nothing can be read behind it. Remove the rest of the path, or take an attribute that refers to another registry, then publish again.', 1),
    (N'err.ECR-TMPL-0422.formulaAttributeNoReferenceHidden', N'en', N'{place}: attribute "{field}" is not a reference, so nothing can be read behind it. Remove the rest of the path, or ask the person who manages the registry which attribute is a reference, then publish again.', 1),
    (N'err.ECR-TMPL-0422.formulaAttributeUnknownHidden', N'en', N'{place}: the registry behind the reference has no attribute "{field}", so in documents there would be no value to read. Correct the expression, or ask the person who manages the registry to add the attribute, then publish again.', 1),
    (N'err.ECR-TMPL-0422.formulaAttributeUnknown', N'en', N'{place}: registry "{registry}" has no attribute "{field}", so in documents there would be no value to read. Correct the expression, or add the attribute to the registry, then publish again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- FX-formula-attribute ── end of section ──
