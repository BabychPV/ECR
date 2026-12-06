-- COLL:ui-dialog-shell ── en: оболонка діалогу (FormModal/dialogGuard: «Відкинути зміни?»), пояснення вимкнених кнопок (ReasonModal, Wizard, New user) — тестер 06.12, G1/G2, картка integ-fx-ui-dialogs-fields ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'dialog.discardTitle',     N'en', N'Discard unsaved changes?', 1),
    (N'dialog.discardText',      N'en', N'What you entered in this dialog will be lost.', 1),
    (N'dialog.keepEditing',      N'en', N'Keep editing', 1),
    (N'dialog.discard',          N'en', N'Discard', 1),
    (N'dialog.reasonRequired',   N'en', N'Enter a reason first.', 1),
    (N'dialog.reasonMinLength',  N'en', N'Enter a reason of at least {min} characters.', 1),
    (N'wizard.nextBlocked',      N'en', N'Complete this step to continue.', 1),
    (N'security.loginRequired',  N'en', N'Enter the login first.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:ui-dialog-shell ── кінець секції ──

-- COLL:ui-dialog-shell ── ru/kz: ті самі тексти; en — порцією вище ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'dialog.discardTitle',     N'ru', N'Отменить несохранённые изменения?'),
    (N'dialog.discardTitle',     N'kz', N'Сақталмаған өзгерістерден бас тарту керек пе?'),
    (N'dialog.discardText',      N'ru', N'Введённое в этом окне будет потеряно.'),
    (N'dialog.discardText',      N'kz', N'Осы терезеде енгізілген деректер жоғалады.'),
    (N'dialog.keepEditing',      N'ru', N'Продолжить ввод'),
    (N'dialog.keepEditing',      N'kz', N'Енгізуді жалғастыру'),
    (N'dialog.discard',          N'ru', N'Отменить'),
    (N'dialog.discard',          N'kz', N'Бас тарту'),
    (N'dialog.reasonRequired',   N'ru', N'Сначала укажите причину.'),
    (N'dialog.reasonRequired',   N'kz', N'Алдымен себебін көрсетіңіз.'),
    (N'dialog.reasonMinLength',  N'ru', N'Укажите причину не короче {min} символов.'),
    (N'dialog.reasonMinLength',  N'kz', N'Кемінде {min} таңбадан тұратын себепті көрсетіңіз.'),
    (N'wizard.nextBlocked',      N'ru', N'Заполните этот шаг, чтобы продолжить.'),
    (N'wizard.nextBlocked',      N'kz', N'Жалғастыру үшін осы қадамды толтырыңыз.'),
    (N'security.loginRequired',  N'ru', N'Сначала укажите имя входа.'),
    (N'security.loginRequired',  N'kz', N'Алдымен кіру атын көрсетіңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- COLL:ui-dialog-shell ── кінець секції ──

-- COLL:ui-dialog-shell ── змінені тексти наявних ключів (C-03, тестер 06.12): «пароль видає сервер» суперечило підказці
-- поля «сервер паролів не генерує — передайте його самі». Епілог оновлює, лише поки в базі стоїть САМЕ старе значення.
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'security.localHint', N'en', N'A one-time password is issued by the server and must be changed at first sign-in.', N'A local account signs in with this password; it must be changed at the first sign-in.'),
    (N'security.localHint', N'ru', N'Одноразовый пароль выдаётся сервером, и его нужно сменить при первом входе.', N'Локальная учётная запись входит с этим паролем; при первом входе его нужно сменить.'),
    (N'security.localHint', N'kz', N'Бір реттік құпиясөзді сервер береді, оны алғашқы кіру кезінде өзгерту қажет.', N'Жергілікті тіркелгі осы құпиясөзбен кіреді; алғашқы кіру кезінде оны өзгерту қажет.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- COLL:ui-dialog-shell ── кінець секції ──
