-- PERMITS: permits ── ECR-PRM-4092 ── ru/kz: перетин чинності, життєвий цикл дозволу; власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-PRM-4092', N'ru', N'Сроки действия разрешений пересекаются'),
    (N'err.ECR-PRM-4092', N'kz', N'Рұқсаттардың жарамдылық мерзімдері қиылысады'),
    (N'err.ECR-PRM-4092.overlap', N'ru', N'Разрешение «{number}» пересекается по времени с другим действующим разрешением того же номера. Измените его даты или сначала завершите другое разрешение.'),
    (N'err.ECR-PRM-4092.overlap', N'kz', N'«{number}» рұқсаты сол нөмірдегі басқа жарамды рұқсатпен уақыт бойынша қиылысады. Оның күндерін өзгертіңіз немесе алдымен басқа рұқсатты аяқтаңыз.'),
    (N'err.ECR-PRM-4096.notActive', N'ru', N'Разрешение «{number}» в состоянии «{status}»: это возможно только для действующего разрешения. Обновите страницу, чтобы увидеть его состояние сейчас.'),
    (N'err.ECR-PRM-4096.notActive', N'kz', N'«{number}» рұқсаты «{status}» күйінде: бұл тек жарамды рұқсат үшін мүмкін. Қазіргі күйін көру үшін бетті жаңартыңыз.'),
    (N'err.ECR-PRM-4096.notRenewable', N'ru', N'Разрешение «{number}» - черновик: продлевать можно только действующее или закончившееся разрешение. Активируйте черновик или измените его даты.'),
    (N'err.ECR-PRM-4096.notRenewable', N'kz', N'«{number}» рұқсаты - жоба: тек жарамды немесе аяқталған рұқсатты ұзартуға болады. Жобаны белсендіріңіз немесе оның күндерін өзгертіңіз.'),
    (N'err.ECR-PRM-0422.endReasonTooShort', N'ru', N'Причина досрочного завершения разрешения должна содержать не менее {min} символов.'),
    (N'err.ECR-PRM-0422.endReasonTooShort', N'kz', N'Рұқсатты мерзімінен бұрын аяқтау себебі кемінде {min} таңба болуы керек.'),
    (N'err.ECR-PRM-0422.endDateOutOfRange', N'ru', N'Дата завершения {endDate} должна быть позже начала {from} и не позже текущего окончания {to}.'),
    (N'err.ECR-PRM-0422.endDateOutOfRange', N'kz', N'Аяқталу күні {endDate} басталудан {from} кейін және ағымдағы аяқталудан {to} кеш болмауы керек.'),
    (N'err.ECR-PRM-0422.renewRowInvalid', N'ru', N'Строку «{rowCode}» таблицы «{tableCode}» не удалось скопировать в новый черновик: {reason}.'),
    (N'err.ECR-PRM-0422.renewRowInvalid', N'kz', N'«{tableCode}» кестесінің «{rowCode}» жолын жаңа жобаға көшіру мүмкін болмады: {reason}.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PERMITS: permits ── ECR-PRM-4092 ── ru/kz ── кінець секції ──
-- PERMITS: permits ── en: читання дозволів — фільтри переліку (PM-04) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-PRM-0422.statusUnknown', N'en', N'The status "{status}" does not exist. Use Draft, Active or Expired.', 1),
    (N'err.ECR-PRM-0422.cursorInvalid', N'en', N'The page cursor of the permit list is not valid. Start from the first page.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PERMITS: permits ── читання ── кінець секції ──

-- PERMITS: permits ── en: ECR-PRM-4092 і життєвий цикл дозволу (PM-04) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-PRM-4092', N'en', N'Permit validity overlaps', 1),
    (N'err.ECR-PRM-4092.overlap', N'en', N'The permit "{number}" overlaps in time with another active permit of the same number. Change its dates, or end the other permit first.', 1),
    (N'err.ECR-PRM-4096.notActive', N'en', N'The permit "{number}" is in the state "{status}": this is only possible for an active permit. Reload the page to see its state now.', 1),
    (N'err.ECR-PRM-4096.notRenewable', N'en', N'The permit "{number}" is a draft: only an active or expired permit can be renewed. Activate the draft or change its dates instead.', 1),
    (N'err.ECR-PRM-0422.endReasonTooShort', N'en', N'The reason for ending the permit early must have at least {min} characters.', 1),
    (N'err.ECR-PRM-0422.endDateOutOfRange', N'en', N'The end date {endDate} must be after the start {from} and not later than the current end {to}.', 1),
    (N'err.ECR-PRM-0422.renewRowInvalid', N'en', N'Row "{rowCode}" of table "{tableCode}" could not be copied into the new draft: {reason}. Correct the row in the old permit and renew again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PERMITS: permits ── ECR-PRM-4092 ── кінець секції ──
