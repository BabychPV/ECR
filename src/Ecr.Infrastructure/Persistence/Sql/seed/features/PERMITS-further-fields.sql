-- PERMITS:further-fields ── ru/kz: header fields of a permit without a role (integ-permit-header-further-fields) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-PRM-0422.fieldUnknown', N'ru', N'Разрешение не сохранено: в этом типе разрешения нет поля «{item}». Возможно, тип изменили. Обновите страницу и введите значение снова.'),
    (N'err.ECR-PRM-0422.fieldUnknown', N'kz', N'Рұқсат сақталмады: бұл рұқсат түрінде «{item}» өрісі жоқ. Түр өзгертілген болуы мүмкін. Бетті жаңартып, мәнді қайта енгізіңіз.'),
    (N'err.ECR-PRM-0422.fieldValueInvalid', N'ru', N'Разрешение не сохранено: значение поля «{item}» не подходит к типу данных этого поля. Исправьте значение и сохраните снова.'),
    (N'err.ECR-PRM-0422.fieldValueInvalid', N'kz', N'Рұқсат сақталмады: «{item}» өрісінің мәні оның деректер түріне сәйкес келмейді. Мәнді түзетіп, қайта сақтаңыз.'),
    (N'err.ECR-PRM-0422.fieldNumberTooLong', N'ru', N'Разрешение не сохранено: в числе поля «{item}» слишком много цифр. Можно не больше {before} цифр до запятой, {after} после неё и {total} всего. Сократите число и сохраните снова.'),
    (N'err.ECR-PRM-0422.fieldNumberTooLong', N'kz', N'Рұқсат сақталмады: «{item}» өрісіндегі санда цифр тым көп. Үтірге дейін {before}, үтірден кейін {after}, барлығы {total} цифрдан аспауы керек. Санды қысқартып, қайта сақтаңыз.'),
    (N'err.ECR-REG-0422.valueNumberTooLong', N'ru', N'В числе «{value}» слишком много цифр. Можно не больше {before} цифр до запятой, {after} после неё и {total} всего. Сократите число и повторите.'),
    (N'err.ECR-REG-0422.valueNumberTooLong', N'kz', N'«{value}» санында цифр тым көп. Үтірге дейін {before}, үтірден кейін {after}, барлығы {total} цифрдан аспауы керек. Санды қысқартып, қайталаңыз.'),
    (N'err.ECR-PRM-0422.fieldsRequired', N'ru', N'Ничего не сохранено: в этом типе разрешения обязательно заполнить: {fields}. Заполните, сохраните разрешение и повторите действие.'),
    (N'err.ECR-PRM-0422.fieldsRequired', N'kz', N'Ештеңе сақталмады: бұл рұқсат түрінде міндетті түрде толтырылатын өрістер: {fields}. Толтырып, рұқсатты сақтаңыз да, әрекетті қайталаңыз.'),
    (N'permits.further.title', N'ru', N'Дополнительные сведения'),
    (N'permits.further.title', N'kz', N'Қосымша мәліметтер'),
    (N'permits.further.required', N'ru', N'Заполните это поле.'),
    (N'permits.further.required', N'kz', N'Бұл өрісті толтырыңыз.'),
    (N'permits.further.number', N'ru', N'Введите число.'),
    (N'permits.further.number', N'kz', N'Сан енгізіңіз.'),
    (N'permits.further.integer', N'ru', N'Введите целое число.'),
    (N'permits.further.integer', N'kz', N'Бүтін сан енгізіңіз.'),
    (N'permits.further.numberTooLong', N'ru', N'Слишком много цифр: можно не больше {before} до запятой, {after} после неё и {total} всего.'),
    (N'permits.further.numberTooLong', N'kz', N'Цифр тым көп: үтірге дейін {before}, үтірден кейін {after}, барлығы {total} цифрдан аспауы керек.'),
    (N'permits.further.nothingSaved', N'ru', N'Ничего не сохранено. Исправьте отмеченные поля: {count}.'),
    (N'permits.further.nothingSaved', N'kz', N'Ештеңе сақталмады. Белгіленген өрістерді түзетіңіз: {count}.'),
    (N'permits.further.showEmpty', N'ru', N'Показать пустые поля: {count}'),
    (N'permits.further.showEmpty', N'kz', N'Бос өрістерді көрсету: {count}'),
    (N'permits.further.optionalLater', N'ru', N'Необязательные поля, которые можно заполнить позже на странице разрешения: {count}.'),
    (N'permits.further.optionalLater', N'kz', N'Кейін рұқсат бетінде толтыруға болатын міндетті емес өрістер: {count}.'),
    (N'permits.further.correct', N'ru', N'Заполните или исправьте отмеченные поля: {count}.'),
    (N'permits.further.correct', N'kz', N'Белгіленген өрістерді толтырыңыз немесе түзетіңіз: {count}.'),
    (N'permits.further.renewText', N'ru', N'Теперь в этом типе разрешения эти поля обязательны. Введённые здесь значения попадут в новое разрешение.'),
    (N'permits.further.renewText', N'kz', N'Енді бұл рұқсат түрінде осы өрістер міндетті. Мұнда енгізілген мәндер жаңа рұқсатқа жазылады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO

-- PERMITS:further-fields ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-PRM-0422.fieldUnknown', N'en', N'The permit wasn’t saved: this permit type has no field "{item}". The type may have changed. Refresh the page and enter the value again.', 1),
    (N'err.ECR-PRM-0422.fieldValueInvalid', N'en', N'The permit wasn’t saved: the value of the field "{item}" doesn’t fit the data type of this field. Correct the value and save again.', 1),
    (N'err.ECR-PRM-0422.fieldNumberTooLong', N'en', N'The permit wasn’t saved: the number in the field "{item}" has too many digits. At most {before} digits before the decimal point, {after} after it and {total} in all are stored. Shorten the number and save again.', 1),
    (N'err.ECR-REG-0422.valueNumberTooLong', N'en', N'The number "{value}" has too many digits. At most {before} digits before the decimal point, {after} after it and {total} in all are stored. Shorten the number and try again.', 1),
    (N'err.ECR-PRM-0422.fieldsRequired', N'en', N'Nothing was saved: this permit type requires a value in: {fields}. Fill it in, save the permit, then repeat the action.', 1),
    (N'permits.further.title', N'en', N'Further details', 1),
    (N'permits.further.required', N'en', N'Fill in this field.', 1),
    (N'permits.further.number', N'en', N'Enter a number.', 1),
    (N'permits.further.integer', N'en', N'Enter a whole number.', 1),
    (N'permits.further.numberTooLong', N'en', N'Too many digits: at most {before} before the decimal point, {after} after it and {total} in all.', 1),
    (N'permits.further.nothingSaved', N'en', N'Nothing was saved. Correct the marked fields: {count}.', 1),
    (N'permits.further.showEmpty', N'en', N'Show empty fields: {count}', 1),
    (N'permits.further.optionalLater', N'en', N'Optional fields you can fill in later, on the permit page: {count}.', 1),
    (N'permits.further.correct', N'en', N'Fill in or correct the marked fields: {count}.', 1),
    (N'permits.further.renewText', N'en', N'This permit type requires these fields now. The values you enter here go into the new permit.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

-- PERMITS:further-fields ── removed: the permit form shows and fills fields without a role now ──
INSERT INTO #UiRemoved ([Key], Lang, OldVal)
SELECT v.[Key], v.Lang, v.OldVal
  FROM (VALUES
    (N'err.ECR-PRM-0422.headerRequiredWithoutRole', N'ru', N'Тип не опубликован: поле разрешения «{item}» обязательное, но без роли. Форма разрешения заполняет только поля с ролью, поэтому новое разрешение никто не смог бы сохранить. Снимите «Обязательное» или задайте полю роль.'),
    (N'err.ECR-PRM-0422.headerRequiredWithoutRole', N'kz', N'Түр жарияланған жоқ: «{item}» рұқсат өрісі міндетті, бірақ рөлі жоқ. Рұқсат формасы тек рөлі бар өрістерді толтырады, сондықтан жаңа рұқсатты ешкім сақтай алмас еді. «Міндетті» белгісін алып тастаңыз немесе өріске рөл беріңіз.'),
    (N'err.ECR-PRM-0422.headerRequiredWithoutRole', N'en', N'The type wasn’t published: the permit field "{item}" is required but has no role. The permit form fills only fields with a role, so nobody could save a new permit. Turn "Required" off or give the field a role.'),
    (N'permits.editor.header.notOnForm', N'ru', N'Форма разрешения пока не показывает это поле: сейчас в ней видны только поля с ролью.'),
    (N'permits.editor.header.notOnForm', N'kz', N'Рұқсат формасы бұл өрісті әзірге көрсетпейді: қазір онда тек рөлі бар өрістер көрінеді.'),
    (N'permits.editor.header.notOnForm', N'en', N'The permit form doesn’t show this field yet: for now it shows only fields with a role.')
       ) AS v ([Key], Lang, OldVal)
OPTION (RECOMPILE);
GO
