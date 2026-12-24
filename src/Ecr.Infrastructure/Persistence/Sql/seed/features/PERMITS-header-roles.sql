-- PERMITS:header-roles ── ru/kz: roles of the permit header and its checks (integ-permit-field-roles, header editor) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-PRM-0422.headerFieldCodeInvalid', N'ru', N'Код «{item}» поля разрешения недопустим: используйте латинские буквы, цифры и подчёркивание, первой должна быть буква.'),
    (N'err.ECR-PRM-0422.headerFieldCodeInvalid', N'kz', N'Рұқсат өрісінің «{item}» коды жарамайды: латын әріптерін, цифрларды және астын сызу белгісін қолданыңыз, бірінші таңба әріп болуы керек.'),
    (N'err.ECR-PRM-0422.headerFieldDuplicate', N'ru', N'Поле разрешения «{item}» указано дважды. Удалите одно из них или задайте другой код.'),
    (N'err.ECR-PRM-0422.headerFieldDuplicate', N'kz', N'«{item}» рұқсат өрісі екі рет көрсетілген. Біреуін жойыңыз немесе басқа код беріңіз.'),
    (N'err.ECR-PRM-0422.headerFieldType', N'ru', N'Поле разрешения «{item}» не может иметь тип «{dataType}». Выберите текст, число, да / нет или дату.'),
    (N'err.ECR-PRM-0422.headerFieldType', N'kz', N'«{item}» рұқсат өрісінің түрі «{dataType}» бола алмайды. Мәтінді, санды, иә / жоқ немесе күнді таңдаңыз.'),
    (N'err.ECR-PRM-0422.headerTooManyFields', N'ru', N'В данных разрешения может быть не более {max} полей. Удалите лишние.'),
    (N'err.ECR-PRM-0422.headerTooManyFields', N'kz', N'Рұқсат деректерінде ең көбі {max} өріс бола алады. Артығын жойыңыз.'),
    (N'err.ECR-PRM-0422.headerWithoutKey', N'ru', N'В данных разрешения нет ключевого поля, поэтому два разрешения нельзя было бы различить. Отметьте хотя бы одно поле как часть ключа.'),
    (N'err.ECR-PRM-0422.headerWithoutKey', N'kz', N'Рұқсат деректерінде кілт өрісі жоқ, сондықтан екі рұқсатты ажырату мүмкін болмас еді. Кемінде бір өрісті кілттің бөлігі деп белгілеңіз.'),
    (N'err.ECR-PRM-0422.headerFieldRemoved', N'ru', N'Поле разрешения «{item}» опубликовано, удалить его нельзя: в разрешениях есть его значения. Оставьте его в типе; роль у него можно убрать.'),
    (N'err.ECR-PRM-0422.headerFieldRemoved', N'kz', N'«{item}» рұқсат өрісі жарияланған, оны жоюға болмайды: рұқсаттарда оның мәндері бар. Оны түрде қалдырыңыз; рөлін алып тастауға болады.'),
    (N'err.ECR-PRM-0422.headerFieldRetyped', N'ru', N'Тип опубликованного поля разрешения «{item}» изменить нельзя (сейчас {dataType}): в разрешениях есть его значения. Добавьте новое поле нужного типа и перенесите роль на него.'),
    (N'err.ECR-PRM-0422.headerFieldRetyped', N'kz', N'Жарияланған «{item}» рұқсат өрісінің түрін өзгертуге болмайды (қазір {dataType}): рұқсаттарда оның мәндері бар. Қажетті түрдегі жаңа өріс қосып, рөлді соған ауыстырыңыз.'),
    (N'err.ECR-PRM-0422.headerKeyChanged', N'ru', N'Ключ данных разрешения опубликован, изменить его нельзя: по нему различаются разрешения. Верните ключ, каким он был.'),
    (N'err.ECR-PRM-0422.headerKeyChanged', N'kz', N'Рұқсат деректерінің кілті жарияланған, оны өзгертуге болмайды: рұқсаттар сол арқылы ажыратылады. Кілтті бұрынғы күйіне қайтарыңыз.'),
    (N'err.ECR-PRM-0422.headerRoleRequired', N'ru', N'Тип не опубликован: ни у одного поля разрешения нет роли «{role}», без неё разрешения не работают. Выберите для неё поле в блоке «Что использует система» и опубликуйте тип.'),
    (N'err.ECR-PRM-0422.headerRoleRequired', N'kz', N'Түр жарияланған жоқ: рұқсаттың ешбір өрісінде «{role}» рөлі жоқ, онсыз рұқсаттар жұмыс істемейді. «Жүйе не қолданады» бөлімінде оған өріс таңдап, түрді жариялаңыз.'),
    (N'err.ECR-PRM-0422.headerRequiredWithoutRole', N'ru', N'Тип не опубликован: поле разрешения «{item}» обязательное, но без роли. Форма разрешения заполняет только поля с ролью, поэтому новое разрешение никто не смог бы сохранить. Снимите «Обязательное» или задайте полю роль.'),
    (N'err.ECR-PRM-0422.headerRequiredWithoutRole', N'kz', N'Түр жарияланған жоқ: «{item}» рұқсат өрісі міндетті, бірақ рөлі жоқ. Рұқсат формасы тек рөлі бар өрістерді толтырады, сондықтан жаңа рұқсатты ешкім сақтай алмас еді. «Міндетті» белгісін алып тастаңыз немесе өріске рөл беріңіз.'),
    (N'err.ECR-PRM-0422.headerRoleApprovedMonths', N'ru', N'Тип не опубликован: роль «{role}» читают отчёты согласованных месяцев ({count}): {months}. В новом поле у разрешений за эти месяцы другие значения, и отчёты изменились бы. Верните месяцы в работу и опубликуйте тип снова. Если месяц вернуть нельзя (проект в архиве или месяц вне его срока), оставьте роль у прежнего поля.'),
    (N'err.ECR-PRM-0422.headerRoleApprovedMonths', N'kz', N'Түр жарияланған жоқ: «{role}» рөлін бекітілген айлардың есептері оқиды ({count}): {months}. Жаңа өрісте осы айлардағы рұқсаттардың мәндері басқа, сондықтан есептер өзгерер еді. Айларды жұмысқа қайтарып, түрді қайта жариялаңыз. Егер айды қайтару мүмкін болмаса (жоба мұрағатта немесе ай оның мерзімінен тыс), рөлді бұрынғы өрісте қалдырыңыз.'),
    (N'permits.headerRole.permitNumber', N'ru', N'Номер разрешения'),
    (N'permits.headerRole.permitNumber', N'kz', N'Рұқсат нөмірі'),
    (N'permits.headerRole.permitLocation', N'ru', N'Расположение'),
    (N'permits.headerRole.permitLocation', N'kz', N'Орналасқан жері'),
    (N'permits.headerRole.permitIssueDate', N'ru', N'Дата выдачи'),
    (N'permits.headerRole.permitIssueDate', N'kz', N'Берілген күні'),
    (N'permits.headerRole.permitActualEnd', N'ru', N'Фактическая дата окончания'),
    (N'permits.headerRole.permitActualEnd', N'kz', N'Нақты аяқталу күні'),
    (N'permits.headerRole.reportForm300', N'ru', N'Столбец Form300'),
    (N'permits.headerRole.reportForm300', N'kz', N'Form300 бағаны'),
    (N'permits.headerRole.reportForm301', N'ru', N'Столбец Form301'),
    (N'permits.headerRole.reportForm301', N'kz', N'Form301 бағаны'),
    (N'permits.headerRole.reportForm302', N'ru', N'Столбец Form302'),
    (N'permits.headerRole.reportForm302', N'kz', N'Form302 бағаны'),
    (N'permits.headerRole.reportTox', N'ru', N'Столбец TOx'),
    (N'permits.headerRole.reportTox', N'kz', N'TOx бағаны'),
    (N'permits.headerRole.columnsTitle', N'ru', N'Постоянные столбцы-признаки отчёта по разрешениям (используется {used} из {total})'),
    (N'permits.headerRole.columnsTitle', N'kz', N'Рұқсаттар есебінің тұрақты белгі бағандары ({total} ішінен {used} қолданылады)'),
    (N'permits.headerRole.columnsNote', N'ru', N'Только для этих существующих столбцов. Правила могут использовать любой признак и без них.'),
    (N'permits.headerRole.columnsNote', N'kz', N'Тек осы бар бағандар үшін. Ережелер кез келген белгіні оларсыз да қолдана алады.'),
    (N'permits.headerRole.impact.permitNumber', N'ru', N'После публикации страницы разрешений, документы и отчёты показывают номер всех разрешений ({count}) из нового поля.'),
    (N'permits.headerRole.impact.permitNumber', N'kz', N'Жарияланғаннан кейін рұқсат беттері, құжаттар мен есептер барлық рұқсаттың ({count}) нөмірін жаңа өрістен көрсетеді.'),
    (N'permits.headerRole.impact.permitLocation', N'ru', N'После публикации разрешение подбирается к объекту документа по новому полю, для всех разрешений ({count}).'),
    (N'permits.headerRole.impact.permitLocation', N'kz', N'Жарияланғаннан кейін рұқсат құжаттың нысанына жаңа өріс бойынша таңдалады, барлық рұқсат үшін ({count}).'),
    (N'permits.headerRole.impact.permitIssueDate', N'ru', N'После публикации страницы разрешений и отчёты берут дату выдачи всех разрешений ({count}) из нового поля.'),
    (N'permits.headerRole.impact.permitIssueDate', N'kz', N'Жарияланғаннан кейін рұқсат беттері мен есептер барлық рұқсаттың ({count}) берілген күнін жаңа өрістен алады.'),
    (N'permits.headerRole.impact.permitActualEnd', N'ru', N'После публикации страницы разрешений и отчёты берут фактическую дату окончания всех разрешений ({count}) из нового поля.'),
    (N'permits.headerRole.impact.permitActualEnd', N'kz', N'Жарияланғаннан кейін рұқсат беттері мен есептер барлық рұқсаттың ({count}) нақты аяқталу күнін жаңа өрістен алады.'),
    (N'permits.headerRole.impact.reportDays', N'ru', N'Срок действия разрешений не меняется, но по этой дате отчёты определяют, к какому разрешению относится день, в том числе за прошлые месяцы. Если от этого изменятся согласованные месяцы, публикация будет отклонена.'),
    (N'permits.headerRole.impact.reportDays', N'kz', N'Рұқсаттардың қолданылу мерзімі өзгермейді, бірақ есептер күннің қай рұқсатқа жататынын осы күн бойынша анықтайды, өткен айларды қоса. Егер бұдан бекітілген айлар өзгеретін болса, жариялау қабылданбайды.'),
    (N'permits.headerRole.impact.reportColumn', N'ru', N'Одноимённый столбец отчёта покажет новое поле после публикации.'),
    (N'permits.headerRole.impact.reportColumn', N'kz', N'Аттас есеп бағаны жарияланғаннан кейін жаңа өрісті көрсетеді.'),
    (N'permits.headerRole.fields', N'ru', N'полей: {count}'),
    (N'permits.headerRole.fields', N'kz', N'өріс саны: {count}'),
    (N'permits.headerRole.addField', N'ru', N'Добавить поле'),
    (N'permits.headerRole.addField', N'kz', N'Өріс қосу'),
    (N'permits.headerRole.addFlag', N'ru', N'Добавить признак'),
    (N'permits.headerRole.addFlag', N'kz', N'Белгі қосу')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO

-- PERMITS:header-roles ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-PRM-0422.headerFieldCodeInvalid', N'en', N'The code "{item}" of a permit field isn’t allowed: use Latin letters, digits and underscore, starting with a letter.', 1),
    (N'err.ECR-PRM-0422.headerFieldDuplicate', N'en', N'The permit field "{item}" is listed twice. Remove one of them or give it another code.', 1),
    (N'err.ECR-PRM-0422.headerFieldType', N'en', N'The permit field "{item}" can’t have the type "{dataType}". Choose text, a number, yes / no or a date.', 1),
    (N'err.ECR-PRM-0422.headerTooManyFields', N'en', N'Permit details can have at most {max} fields. Remove the ones you don’t need.', 1),
    (N'err.ECR-PRM-0422.headerWithoutKey', N'en', N'Permit details have no key field, so two permits couldn’t be told apart. Mark at least one field as part of the key.', 1),
    (N'err.ECR-PRM-0422.headerFieldRemoved', N'en', N'The permit field "{item}" is published and can’t be removed: permits hold its values. Leave it in the type; you can take its role away.', 1),
    (N'err.ECR-PRM-0422.headerFieldRetyped', N'en', N'The type of the published permit field "{item}" can’t be changed (it is {dataType}): permits hold its values. Add a new field of the type you need and move the role to it.', 1),
    (N'err.ECR-PRM-0422.headerKeyChanged', N'en', N'The key of the permit details is published and can’t be changed: permits are told apart by it. Put the key back as it was.', 1),
    (N'err.ECR-PRM-0422.headerRoleRequired', N'en', N'The type wasn’t published: no permit field has the role "{role}", and permits can’t work without it. Choose a field for it in "What the system uses", then publish.', 1),
    (N'err.ECR-PRM-0422.headerRequiredWithoutRole', N'en', N'The type wasn’t published: the permit field "{item}" is required but has no role. The permit form fills only fields with a role, so nobody could save a new permit. Turn "Required" off or give the field a role.', 1),
    (N'err.ECR-PRM-0422.headerRoleApprovedMonths', N'en', N'The type wasn’t published: the reports of approved months ({count}) read the role "{role}": {months}. The new field holds other values for the permits of these months, so the reports would change. Reopen the months and publish the type again. If a month can’t be reopened (its project is archived or doesn’t cover it), leave the role with its present field.', 1),
    (N'permits.headerRole.permitNumber', N'en', N'Permit number', 1),
    (N'permits.headerRole.permitLocation', N'en', N'Location', 1),
    (N'permits.headerRole.permitIssueDate', N'en', N'Issue date', 1),
    (N'permits.headerRole.permitActualEnd', N'en', N'Actual end date', 1),
    (N'permits.headerRole.reportForm300', N'en', N'Column Form300', 1),
    (N'permits.headerRole.reportForm301', N'en', N'Column Form301', 1),
    (N'permits.headerRole.reportForm302', N'en', N'Column Form302', 1),
    (N'permits.headerRole.reportTox', N'en', N'Column TOx', 1),
    (N'permits.headerRole.columnsTitle', N'en', N'Fixed flag columns of the permit report ({used} of {total} used)', 1),
    (N'permits.headerRole.columnsNote', N'en', N'Only for these existing columns. Rules can use any flag without them.', 1),
    (N'permits.headerRole.impact.permitNumber', N'en', N'After publishing, permit pages, documents and reports show the number of all {count} permits from the new field.', 1),
    (N'permits.headerRole.impact.permitLocation', N'en', N'After publishing, a permit is matched to the facility of a document by the new field, for all {count} permits.', 1),
    (N'permits.headerRole.impact.permitIssueDate', N'en', N'After publishing, permit pages and reports take the issue date of all {count} permits from the new field.', 1),
    (N'permits.headerRole.impact.permitActualEnd', N'en', N'After publishing, permit pages and reports take the actual end date of all {count} permits from the new field.', 1),
    (N'permits.headerRole.impact.reportDays', N'en', N'The validity period of the permits doesn’t change, but reports decide by this date which permit a day belongs to, past months included. If that would change approved months, publishing is refused.', 1),
    (N'permits.headerRole.impact.reportColumn', N'en', N'The report column of the same name shows the new field after publishing.', 1),
    (N'permits.headerRole.fields', N'en', N'{count} fields', 1),
    (N'permits.headerRole.addField', N'en', N'Add field', 1),
    (N'permits.headerRole.addFlag', N'en', N'Add flag', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PERMITS:header-roles ── end of the section ──

-- PERMITS:header-roles ── removed: the header is no longer the same for every type ──
INSERT INTO #UiRemoved ([Key], Lang, OldVal)
SELECT v.[Key], v.Lang, v.OldVal
  FROM (VALUES
    (N'permits.editor.head.note', N'ru', N'Реквизиты разрешения одинаковы для всех типов и заданы системой, поэтому здесь они показаны только для справки.'),
    (N'permits.editor.head.note', N'kz', N'Рұқсат деректемелері барлық түрлерге бірдей және жүйемен бекітілген, сондықтан мұнда тек көрсетілім үшін берілген.'),
    (N'permits.editor.head.note', N'en', N'Permit details are the same for every type and are fixed by the system, so they are shown here for reference only.')
       ) AS v ([Key], Lang, OldVal)
OPTION (RECOMPILE);
GO
