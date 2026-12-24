-- FX:three-small-cards -- the refusal of a row delete that names visible and hidden approved months at once, and the check
-- `airtypes` on /health/ready (`AirTypesHealthCheck`): the start could not deploy the permit types for air emissions.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-ROW-0409.sharedValueOfApprovedMonthsAndHidden', N'en', N'This row cannot be deleted: its shared values are shown by approved months of the sheets {months}. A sheet you have no access to shows them in approved months too. Return the months you see for editing, and ask the person who approves this document to return the others.', 1),
    (N'health.check.airtypes',  N'en', N'Air permit types', 1),
    (N'health.airtypes.ok',     N'en', N'No deployment of the air permit types is waiting to be repeated.', 1),
    (N'health.airtypes.failed', N'en', N'The permit types for air emissions could not be deployed yet (attempts: {attempts}). The service repeats it by itself, less often each time. If this stays for more than an hour, look for the cause in the service log and restart the service.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-ROW-0409.sharedValueOfApprovedMonthsAndHidden', N'ru', N'Строку нельзя удалить: её общие значения показывают утверждённые месяцы листов {months}. Их показывает и лист, к которому у вас нет доступа, в утверждённых месяцах. Верните на редактирование те месяцы, которые вы видите, а об остальных попросите того, кто утверждает этот документ.'),
    (N'err.ECR-ROW-0409.sharedValueOfApprovedMonthsAndHidden', N'kz', N'Бұл жолды жоюға болмайды: оның ортақ мәндерін мына парақтардың бекітілген айлары көрсетеді: {months}. Оларды сізге қолжетімсіз парақ та бекітілген айларында көрсетеді. Өзіңіз көретін айларды өңдеуге қайтарыңыз, ал қалғандарын осы құжатты бекітетін адамнан сұраңыз.'),
    (N'health.check.airtypes',  N'ru', N'Типы разрешений на выбросы'),
    (N'health.check.airtypes',  N'kz', N'Шығарынды рұқсаттарының түрлері'),
    (N'health.airtypes.ok',     N'ru', N'Нет развёртывания типов разрешений на выбросы, ожидающего повтора.'),
    (N'health.airtypes.ok',     N'kz', N'Шығарынды рұқсаттарының түрлерін қайта орналастыруды күтіп тұрған ештеңе жоқ.'),
    (N'health.airtypes.failed', N'ru', N'Типы разрешений на выбросы пока не удалось развернуть (попыток: {attempts}). Служба повторяет это сама, каждый раз реже. Если так остаётся дольше часа, найдите причину в журнале службы и перезапустите службу.'),
    (N'health.airtypes.failed', N'kz', N'Шығарынды рұқсаттарының түрлерін әзірге орналастыру мүмкін болмады (әрекет саны: {attempts}). Қызмет мұны өзі қайталайды, әр жолы сирегірек. Бұл бір сағаттан артық созылса, себебін қызмет журналынан тауып, қызметті қайта іске қосыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
