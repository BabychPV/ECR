-- PROJECTS:window ── ✎ project-window (етап 2, §5.2 п. 7): повторне відкриття не далі кінця вікна проєкту ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-PRD-0422.reopenUntilAfterWindow', N'en', N'The reopen deadline {until} is later than the end of the project window {windowEnd}. Choose a moment within the project window.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-PRD-0422.reopenUntilAfterWindow', N'ru', N'Срок переоткрытия {until} позже конца окна проекта {windowEnd}. Выберите момент в пределах окна проекта.'),
    (N'err.ECR-PRD-0422.reopenUntilAfterWindow', N'kz', N'{until} қайта ашу мерзімі жоба терезесінің соңынан ({windowEnd}) кеш. Жоба терезесі шегіндегі уақытты таңдаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PROJECTS:window ── ✎ етап 2 (§5.2 пп. 4–6, рішення 24-A): дії над вікном, правилом шаблону, власником ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-REQ-0422.windowOffsetOutOfRange', N'en', N'The window offset must be from {min} to {max} days.', 1),
    (N'err.ECR-REQ-0422.windowReasonRequired',   N'en', N'Enter the reason for the window change (up to {max} characters).', 1),
    (N'err.ECR-REQ-0422.projectOwnerUnknown',    N'en', N'User {userId} does not exist.', 1),
    (N'err.ECR-REQ-0422.templateRulePolicy',     N'en', N'A monthly rule needs a period policy; other rules take none.', 1),
    (N'err.ECR-REQ-0422.templateWindowWider',    N'en', N'The template window offset must be from 0 to the project window offset ({max} days).', 1),
    (N'err.ECR-PRD-0409.projectArchivedWindow',  N'en', N'Project "{projectCode}" is archived: its window, template rules and owner cannot be changed.', 1),
    (N'err.ECR-PRD-0409.templateWindowWider',    N'en', N'These templates have a window wider than the new project window: {templates}. Narrow them first.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-REQ-0422.windowOffsetOutOfRange', N'ru', N'Смещение окна должно быть от {min} до {max} дней.'),
    (N'err.ECR-REQ-0422.windowOffsetOutOfRange', N'kz', N'Терезе ығысуы {min} мен {max} күн аралығында болуы керек.'),
    (N'err.ECR-REQ-0422.windowReasonRequired',   N'ru', N'Укажите причину изменения окна (до {max} символов).'),
    (N'err.ECR-REQ-0422.windowReasonRequired',   N'kz', N'Терезені өзгерту себебін көрсетіңіз ({max} таңбаға дейін).'),
    (N'err.ECR-REQ-0422.projectOwnerUnknown',    N'ru', N'Пользователя {userId} не существует.'),
    (N'err.ECR-REQ-0422.projectOwnerUnknown',    N'kz', N'{userId} пайдаланушысы жоқ.'),
    (N'err.ECR-REQ-0422.templateRulePolicy',     N'ru', N'Помесячному правилу нужен набор смещений; другим правилам — нет.'),
    (N'err.ECR-REQ-0422.templateRulePolicy',     N'kz', N'Айлық ережеге ығысулар жиыны қажет; басқа ережелерге қажет емес.'),
    (N'err.ECR-REQ-0422.templateWindowWider',    N'ru', N'Смещение окна шаблона должно быть от 0 до смещения окна проекта ({max} дн.).'),
    (N'err.ECR-REQ-0422.templateWindowWider',    N'kz', N'Үлгі терезесінің ығысуы 0-ден жоба терезесінің ығысуына ({max} күн) дейін болуы керек.'),
    (N'err.ECR-PRD-0409.projectArchivedWindow',  N'ru', N'Проект «{projectCode}» в архиве: его окно, правила шаблонов и владельца изменить нельзя.'),
    (N'err.ECR-PRD-0409.projectArchivedWindow',  N'kz', N'«{projectCode}» жобасы мұрағатта: оның терезесін, үлгі ережелерін және иесін өзгертуге болмайды.'),
    (N'err.ECR-PRD-0409.templateWindowWider',    N'ru', N'У этих шаблонов окно шире нового окна проекта: {templates}. Сначала сузьте их.'),
    (N'err.ECR-PRD-0409.templateWindowWider',    N'kz', N'Бұл үлгілердің терезесі жобаның жаңа терезесінен кең: {templates}. Алдымен оларды тарылтыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PROJECTS:window ── кінець секції ──
