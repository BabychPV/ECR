-- Texts of retiring a registry field (any registry): refusals say what, why and what to do next.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-REG-0422.retireMapped', N'ru', N'Поле {fieldCode} заполняет сопоставление источника {source}. Отключите сопоставление, затем выведите поле из употребления.'),
    (N'err.ECR-REG-0422.retireMapped', N'kz', N'{fieldCode} өрісін {source} дереккөзінің сәйкестендіруі толтырады. Алдымен сәйкестендіруді өшіріп, содан кейін өрісті қолданыстан шығарыңыз.'),
    (N'err.ECR-REG-0422.retireRole', N'ru', N'У поля {fieldCode} есть роль {role}. Передайте роль другому полю, затем выведите это из употребления.'),
    (N'err.ECR-REG-0422.retireRole', N'kz', N'{fieldCode} өрісінде {role} рөлі бар. Рөлді басқа өріске беріп, содан кейін осы өрісті қолданыстан шығарыңыз.'),
    (N'err.ECR-REG-0422.retireKey', N'ru', N'Поле {fieldCode} входит в ключ {key}. Уберите его из ключа на вкладке «Ключи», затем выведите из употребления.'),
    (N'err.ECR-REG-0422.retireKey', N'kz', N'{fieldCode} өрісі {key} кілтіне кіреді. Алдымен оны «Кілттер» қойындысында кілттен алып тастап, содан кейін қолданыстан шығарыңыз.'),
    (N'err.ECR-REG-0422.retireComposition', N'ru', N'По полю {fieldCode} записи принадлежат родительской записи, поэтому вывести его из употребления нельзя.'),
    (N'err.ECR-REG-0422.retireComposition', N'kz', N'{fieldCode} өрісі арқылы жазбалар аталық жазбаға тиесілі, сондықтан оны қолданыстан шығаруға болмайды.'),
    (N'err.ECR-REG-0422.retireRead', N'ru', N'Поле {fieldCode} читает {reader} (всего читающих: {count}). Опубликуйте версию без этого поля, затем выведите его из употребления.'),
    (N'err.ECR-REG-0422.retireRead', N'kz', N'{fieldCode} өрісін {reader} оқиды (оқитындар саны: {count}). Алдымен бұл өрісі жоқ нұсқаны жариялап, содан кейін оны қолданыстан шығарыңыз.'),
    (N'err.ECR-REG-0422.retireCannotTell', N'ru', N'Нельзя определить, читает ли {reader} поле {fieldCode}: имя поля там вычисляется или текст сейчас не разбирается (всего таких: {count}). Напишите имя поля прямо в тексте или исправьте его, опубликуйте и повторите вывод из употребления.'),
    (N'err.ECR-REG-0422.retireCannotTell', N'kz', N'{reader} {fieldCode} өрісін оқитынын анықтау мүмкін емес: онда өріс атауы есептеледі немесе мәтін қазір талданбайды (мұндайлар саны: {count}). Өріс атауын мәтінге тікелей жазыңыз немесе мәтінді түзетіңіз, жариялап, қолданыстан шығаруды қайталаңыз.'),
    (N'err.ECR-REG-0422.publishReadsRetired', N'ru', N'{reader} читает поле {fieldCode} справочника {registryCode}, выведенное из употребления. Верните поле или читайте другое, затем опубликуйте.'),
    (N'err.ECR-REG-0422.publishReadsRetired', N'kz', N'{reader} {registryCode} анықтамалығының қолданыстан шығарылған {fieldCode} өрісін оқиды. Өрісті қайтарыңыз немесе басқасын оқыңыз, содан кейін жариялаңыз.'),
    (N'err.ECR-REG-0422.publishMayReadRetired', N'ru', N'{reader} вычисляет имя поля и может прочитать {fieldCode} справочника {registryCode}, выведенное из употребления. Напишите имя поля прямо в тексте или верните поле, затем опубликуйте.'),
    (N'err.ECR-REG-0422.publishMayReadRetired', N'kz', N'{reader} өріс атауын есептейді және {registryCode} анықтамалығының қолданыстан шығарылған {fieldCode} өрісін оқуы мүмкін. Өріс атауын мәтінге тікелей жазыңыз немесе өрісті қайтарыңыз, содан кейін жариялаңыз.'),
    (N'err.ECR-REG-0422.retiredFieldValue', N'ru', N'Поле {fieldCode} справочника {registryCode} выведено из употребления: его значения только для чтения. Верните поле, чтобы изменить значение.'),
    (N'err.ECR-REG-0422.retiredFieldValue', N'kz', N'{registryCode} анықтамалығының {fieldCode} өрісі қолданыстан шығарылған: мәндері тек оқу үшін. Мәнді өзгерту үшін өрісті қайтарыңыз.'),
    (N'err.ECR-REG-0422.retiredFieldUse', N'ru', N'Поле {fieldCode} справочника {registryCode} выведено из употребления: ему нельзя дать ключ или роль. Сначала верните поле.'),
    (N'err.ECR-REG-0422.retiredFieldUse', N'kz', N'{registryCode} анықтамалығының {fieldCode} өрісі қолданыстан шығарылған: оған кілт не рөл беруге болмайды. Алдымен өрісті қайтарыңыз.'),
    (N'err.ECR-REG-0422.retiredFieldMapping', N'ru', N'Поле выведено из употребления: источник не может его заполнять. Верните поле или выберите другое.'),
    (N'err.ECR-REG-0422.retiredFieldMapping', N'kz', N'Өріс қолданыстан шығарылған: дереккөз оны толтыра алмайды. Өрісті қайтарыңыз немесе басқасын таңдаңыз.'),
    (N'err.ECR-REG-0404.fieldCode', N'ru', N'В справочнике {registryCode} нет поля {fieldCode}.'),
    (N'err.ECR-REG-0404.fieldCode', N'kz', N'{registryCode} анықтамалығында {fieldCode} өрісі жоқ.')
       ) AS v ([Key], Lang, Val)
 OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-REG-0422.retireMapped', N'en', N'A source mapping of {source} still writes field {fieldCode}. Stop the mapping, then retire the field.', 1),
    (N'err.ECR-REG-0422.retireRole', N'en', N'Field {fieldCode} holds the role {role}. Give the role to another field, then retire this one.', 1),
    (N'err.ECR-REG-0422.retireKey', N'en', N'Field {fieldCode} is part of the key {key}. Take it out of the key on the Keys tab, then retire it.', 1),
    (N'err.ECR-REG-0422.retireComposition', N'en', N'Entries belong to their parent through field {fieldCode}, so it can''t be retired.', 1),
    (N'err.ECR-REG-0422.retireRead', N'en', N'{reader} still reads field {fieldCode} (readers: {count}). Publish a version that doesn''t, then retire it.', 1),
    (N'err.ECR-REG-0422.retireCannotTell', N'en', N'We can''t tell whether {reader} still reads field {fieldCode}: it computes the field name, or its text can''t be read now (such readers: {count}). Write the field name as plain text there or fix it, publish, then retire the field again.', 1),
    (N'err.ECR-REG-0422.publishReadsRetired', N'en', N'{reader} reads field {fieldCode} of registry {registryCode}, which is retired. Bring the field back or read another one, then publish.', 1),
    (N'err.ECR-REG-0422.publishMayReadRetired', N'en', N'{reader} computes a field name and may read {fieldCode} of registry {registryCode}, which is retired. Write the field name as plain text or bring the field back, then publish.', 1),
    (N'err.ECR-REG-0422.retiredFieldValue', N'en', N'Field {fieldCode} of registry {registryCode} is retired: its values are read only. Bring the field back to change the value.', 1),
    (N'err.ECR-REG-0422.retiredFieldUse', N'en', N'Field {fieldCode} of registry {registryCode} is retired: it can''t be given a key or a role. Bring it back first.', 1),
    (N'err.ECR-REG-0422.retiredFieldMapping', N'en', N'The field is retired: a source can''t fill it. Bring it back or choose another field.', 1),
    (N'err.ECR-REG-0404.fieldCode', N'en', N'Registry {registryCode} has no field {fieldCode}.', 1)
       ) AS v ([Key], Lang, Val, Scope)
 OPTION (RECOMPILE);
GO
