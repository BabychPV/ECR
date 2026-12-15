-- PROJECTS:archive-banner ── ✎ project-window (етап 7, порція 2, P7b): банер вікна обслуговування нічного перенесення року в архів (усім, хто увійшов) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'maintenance.window.announcedTitle', N'en', N'Archive transfer scheduled', 1),
    (N'maintenance.window.announced', N'en', N'The data of {year} will be moved to the archive starting at {at}. While it runs, saving may pause and background calculations wait.', 1),
    (N'maintenance.window.pausedTitle', N'en', N'Archive transfer in progress', 1),
    (N'maintenance.window.paused', N'en', N'The data of {year} are being moved to the archive. Background calculations and data collection are paused until it finishes; saving may wait for a while.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'maintenance.window.announcedTitle', N'ru', N'Запланирован перенос в архив'),
    (N'maintenance.window.announcedTitle', N'kz', N'Мұрағатқа тасымалдау жоспарланды'),
    (N'maintenance.window.announced', N'ru', N'Данные {year} года будут перенесены в архив, начало в {at}. Во время переноса сохранение может приостановиться, фоновые расчёты подождут.'),
    (N'maintenance.window.announced', N'kz', N'{year} жылғы деректер мұрағатқа көшіріледі, басталуы {at}. Тасымалдау кезінде сақтау тоқтап тұруы мүмкін, фондық есептеулер күтеді.'),
    (N'maintenance.window.pausedTitle', N'ru', N'Идёт перенос в архив'),
    (N'maintenance.window.pausedTitle', N'kz', N'Мұрағатқа тасымалдау жүріп жатыр'),
    (N'maintenance.window.paused', N'ru', N'Данные {year} года переносятся в архив. Фоновые расчёты и сбор данных приостановлены до окончания переноса; сохранение может подождать.'),
    (N'maintenance.window.paused', N'kz', N'{year} жылғы деректер мұрағатқа көшірілуде. Фондық есептеулер мен деректерді жинау тасымалдау аяқталғанша тоқтатылды; сақтау біраз күтуі мүмкін.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PROJECTS:archive-banner ── кінець секції ──
