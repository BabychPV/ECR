-- REG-refusal-texts ── ru/kz: texts of refusals
-- ⚠ kz: working translation, to be checked by the terminologist.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'expr.registryUnknownHidden', N'ru', N'Справочника, на который ведёт ссылка, нет. Попросите того, кто ведёт справочники, проверить ссылку, затем опубликуйте снова.'),
    (N'expr.registryUnknownHidden', N'kz', N'Сілтеме апаратын анықтамалық жоқ. Анықтамалықтарды жүргізетін адамнан сілтемені тексеруді сұраңыз, содан кейін қайта жариялаңыз.'),
    (N'expr.registryFieldUnknownHidden', N'ru', N'В справочнике, на который ведёт ссылка, нет поля «{field}». Исправьте имя поля или попросите того, кто ведёт справочник, добавить его, затем опубликуйте снова.'),
    (N'expr.registryFieldUnknownHidden', N'kz', N'Сілтеме апаратын анықтамалықта «{field}» өрісі жоқ. Өріс атауын түзетіңіз немесе анықтамалықты жүргізетін адамнан оны қосуды сұраңыз, содан кейін қайта жариялаңыз.'),
    (N'expr.registryFieldNotLookupHidden', N'ru', N'Поле «{field}» не является полем типа Lookup, поэтому за ним нечего прочитать. Уберите продолжение пути или возьмите поле, которое ссылается на другой справочник, затем опубликуйте снова.'),
    (N'expr.registryFieldNotLookupHidden', N'kz', N'«{field}» өрісі Lookup түріндегі өріс емес, сондықтан оның артынан ештеңе оқылмайды. Жолдың жалғасын алып тастаңыз немесе басқа анықтамалыққа сілтейтін өрісті алыңыз, содан кейін қайта жариялаңыз.'),
    (N'expr.registryKeyArityHidden', N'ru', N'REGFIND требует частей ключа: {expected}, а передано: {actual}. Спросите у того, кто ведёт справочник, из каких частей состоит ключ и в каком порядке, затем опубликуйте снова.'),
    (N'expr.registryKeyArityHidden', N'kz', N'REGFIND кілттің {expected} бөлігін талап етеді, бірақ {actual} берілді. Анықтамалықты жүргізетін адамнан кілт қандай бөліктерден және қандай ретпен тұратынын сұраңыз, содан кейін қайта жариялаңыз.'),
    (N'expr.registryKeyPartTypeHidden', N'ru', N'Часть ключа {index} в REGFIND должна иметь тип {expected}, а имеет тип {actual}. Передайте значение этого типа, затем опубликуйте снова.'),
    (N'expr.registryKeyPartTypeHidden', N'kz', N'REGFIND кілтінің №{index} бөлігі {expected} түрінде болуы тиіс, бірақ оның түрі — {actual}. Осы түрдегі мәнді беріңіз, содан кейін қайта жариялаңыз.'),
    (N'expr.entryRefMisuseHidden', N'ru', N'Ссылку на запись справочника нельзя использовать в арифметике или сравнивать с числом. Возьмите поле записи (REGFIELD) или сравнивайте её с записью того же справочника, затем опубликуйте снова.'),
    (N'expr.entryRefMisuseHidden', N'kz', N'Анықтамалық жазбасына сілтемені арифметикада қолдануға немесе санмен салыстыруға болмайды. Жазбаның өрісін (REGFIELD) алыңыз немесе оны сол анықтамалықтың жазбасымен салыстырыңыз, содан кейін қайта жариялаңыз.'),
    (N'err.ECR-REG-0422.compositionCycleHidden', N'ru', N'Состав образует цикл: {chain}. Многоточие стоит там, где цикл идёт через другой справочник. Справочник не может быть частью самого себя: выберите другой справочник-родитель или попросите того, кто ведёт справочники, разорвать цикл.'),
    (N'err.ECR-REG-0422.compositionCycleHidden', N'kz', N'Құрам циклді құрайды: {chain}. Көп нүкте цикл басқа анықтамалық арқылы өтетін жерде тұр. Анықтамалық өзінің бөлігі бола алмайды: басқа аталық анықтамалықты таңдаңыз немесе анықтамалықтарды жүргізетін адамнан циклді үзуді сұраңыз.'),
    (N'err.ECR-REG-0422.streamReadsRetiredHidden', N'ru', N'Правило разрешения читает поле {fieldCode}, выведенное из употребления. Выберите в правиле другой признак или попросите того, кто ведёт справочник, вернуть поле, затем сохраните снова.'),
    (N'err.ECR-REG-0422.streamReadsRetiredHidden', N'kz', N'Рұқсат ережесі қолданыстан шығарылған {fieldCode} өрісін оқиды. Ережеде басқа белгіні таңдаңыз немесе анықтамалықты жүргізетін адамнан өрісті қайтаруды сұраңыз, содан кейін қайта сақтаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- REG-refusal-texts ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'expr.registryUnknownHidden', N'en', N'The registry behind the reference does not exist. Ask the person who manages the registries to check the reference, then publish again.', 1),
    (N'expr.registryFieldUnknownHidden', N'en', N'The registry behind the reference has no field "{field}". Correct the name of the field, or ask the person who manages the registry to add it, then publish again.', 1),
    (N'expr.registryFieldNotLookupHidden', N'en', N'Field "{field}" is not a Lookup field, so nothing can be read behind it. Remove the rest of the path, or take a field that refers to another registry, then publish again.', 1),
    (N'expr.registryKeyArityHidden', N'en', N'REGFIND needs {expected} key part(s), but {actual} were given. Ask the person who manages the registry which parts the key has and in what order, then publish again.', 1),
    (N'expr.registryKeyPartTypeHidden', N'en', N'Key part {index} of REGFIND must be {expected}, but it is {actual}. Give a value of this type, then publish again.', 1),
    (N'expr.entryRefMisuseHidden', N'en', N'A reference to an entry of a registry cannot take part in arithmetic or be compared with a number. Take a field of the entry (REGFIELD), or compare it with an entry of the same registry, then publish again.', 1),
    (N'err.ECR-REG-0422.compositionCycleHidden', N'en', N'Composition forms a cycle: {chain}. The dots stand where the cycle goes through another registry. A registry cannot be part of itself: choose another parent registry, or ask the person who manages the registries to break the cycle.', 1),
    (N'err.ECR-REG-0422.streamReadsRetiredHidden', N'en', N'A permit rule reads field {fieldCode}, which is retired. Choose another flag in the rule, or ask the person who manages the registry to bring the field back, then save again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- REG-refusal-texts ── end of section ──
