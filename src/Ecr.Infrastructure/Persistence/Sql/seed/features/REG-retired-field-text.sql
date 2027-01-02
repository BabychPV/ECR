-- REG-retired-field-text ── ru/kz: text of the refusal for a retired field
-- ⚠ kz: working translation, to be checked by the terminologist.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-REG-0422.publishReadsRetiredHidden', N'ru', N'{reader} читает поле «{fieldCode}» справочника, на который ведёт ссылка, а это поле выведено из употребления. Читайте другое поле или попросите того, кто ведёт справочник, вернуть это, затем опубликуйте снова.'),
    (N'err.ECR-REG-0422.publishReadsRetiredHidden', N'kz', N'{reader} сілтеме апаратын анықтамалықтың «{fieldCode}» өрісін оқиды, ал бұл өріс қолданыстан шығарылған. Басқа өрісті оқыңыз немесе анықтамалықты жүргізетін адамнан осы өрісті қайтаруды сұраңыз, содан кейін қайта жариялаңыз.'),
    (N'err.ECR-REG-0422.publishMayReadRetiredHidden', N'ru', N'{reader} вычисляет имя поля и может прочитать выведенное из употребления поле справочника, на который ведёт ссылка. Напишите имя поля прямо в тексте, затем опубликуйте снова.'),
    (N'err.ECR-REG-0422.publishMayReadRetiredHidden', N'kz', N'{reader} өріс атауын есептейді және сілтеме апаратын анықтамалықтың қолданыстан шығарылған өрісін оқуы мүмкін. Өріс атауын мәтінге тікелей жазыңыз, содан кейін қайта жариялаңыз.'),
    (N'err.ECR-REG-0409.definitionChangedHidden', N'ru', N'Тем временем определение справочника, на который ведёт ссылка, было изменено. Проверка шла по прежнему определению, поэтому ничего не сохранено и не опубликовано. Повторите действие.'),
    (N'err.ECR-REG-0409.definitionChangedHidden', N'kz', N'Осы уақытта сілтеме апаратын анықтамалықтың анықтамасы өзгертілді. Тексеру бұрынғы анықтама бойынша жүрді, сондықтан ештеңе сақталмады және жарияланбады. Әрекетті қайталаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- REG-retired-field-text ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-REG-0422.publishReadsRetiredHidden', N'en', N'{reader} reads field "{fieldCode}" of the registry behind the reference, and this field is retired. Read another field, or ask the person who manages the registry to bring this one back, then publish again.', 1),
    (N'err.ECR-REG-0422.publishMayReadRetiredHidden', N'en', N'{reader} computes a field name and may read a retired field of the registry behind the reference. Write the field name as plain text, then publish again.', 1),
    (N'err.ECR-REG-0409.definitionChangedHidden', N'en', N'The definition of the registry behind the reference was changed in the meantime. The check used the earlier definition, so nothing was saved or published. Repeat the action.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- REG-retired-field-text ── end of section ──
