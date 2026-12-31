-- NTF:mail-without-email ── ru/kz: попередження «користувачі без пошти» на екрані правил і джерело адреси (AD) у картці користувача (fx-workflow-mail-silent + integ-ad-email, 16.12); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'notifications.usersWithoutEmailTitle', N'ru', N'Не у всех пользователей есть почта'),
    (N'notifications.usersWithoutEmailTitle', N'kz', N'Барлық пайдаланушыларда пошта жоқ'),
    (N'notifications.usersWithoutEmail', N'ru', N'У {count} из {total} {total|активного пользователя|активных пользователей} нет адреса почты. Письма о подаче, возврате и утверждении листа и письма каналов по ролям до них не дойдут. Заполните адреса в разделе «Пользователи» или дайте входу Windows взять их из Active Directory.'),
    (N'notifications.usersWithoutEmail', N'kz', N'{total} белсенді пайдаланушының {count} пошта мекенжайы жоқ. Парақты тапсыру, қайтару және бекіту туралы хаттар мен рөлдер бойынша арна хаттары оларға жетпейді. Мекенжайларды «Пайдаланушылар» бөлімінде толтырыңыз немесе Windows кіруі оларды Active Directory-ден алсын.'),
    (N'security.emailFromDirectory', N'ru', N'Взят из Active Directory при входе Windows и обновляется оттуда. Если сохранить здесь другой адрес, он станет ручным, и AD его больше не изменит; очищенный адрес AD тоже больше не заполнит.'),
    (N'security.emailFromDirectory', N'kz', N'Windows кіруі кезінде Active Directory-ден алынған және сол жерден жаңартылады. Мұнда басқа мекенжай сақталса, ол қолмен енгізілген болады және AD оны енді өзгертпейді; тазартылған мекенжайды AD енді толтырмайды.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- NTF:mail-without-email ── кінець секції ──
-- NTF:mail-without-email ── en; ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'notifications.usersWithoutEmailTitle', N'en', N'Some users have no email', 1),
    (N'notifications.usersWithoutEmail', N'en', N'{count} of {total} active {total|user|users} {count|has|have} no email address. Mail about submitted, returned and approved sheets and role-based channel mail will not reach them. Fill in addresses under Users, or let Windows sign-in take them from Active Directory.', 1),
    (N'security.emailFromDirectory', N'en', N'Taken from Active Directory at Windows sign-in and kept in sync from there. Saving a different address here makes it manual, and AD will no longer change it; a cleared address is not refilled from AD either.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- NTF:mail-without-email ── кінець секції ──