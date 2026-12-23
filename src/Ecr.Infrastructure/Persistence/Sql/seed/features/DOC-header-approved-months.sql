-- DOC:header-approved-months -- the header of a document stays while a month is approved: ru/kz --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-ACCS-0403.headerApprovedMonths', N'ru', N'Шапку документа нельзя изменить, пока утверждены месяцы: {sheets}. Утверждённый месяц показывает данные шапки. Верните эти месяцы в работу, измените шапку и утвердите месяцы снова.'),
    (N'err.ECR-ACCS-0403.headerApprovedMonths', N'kz', N'Айлар бекітіліп тұрғанда құжаттың тақырып бөлігін өзгертуге болмайды: {sheets}. Бекітілген ай тақырып бөлігінің деректерін көрсетеді. Осы айларды жұмысқа қайтарып, тақырып бөлігін өзгертіңіз де, айларды қайта бекітіңіз.'),
    (N'err.ECR-ACCS-0403.rowPermitApprovedMonths', N'ru', N'Разрешения строки нельзя изменить: с этой даты есть утверждённые месяцы: {sheets}. Разрешения строки общие для всех месяцев. Верните эти месяцы в работу, измените разрешение и утвердите месяцы снова; или выберите дату после них.'),
    (N'err.ECR-ACCS-0403.rowPermitApprovedMonths', N'kz', N'Жолдың рұқсаттарын өзгертуге болмайды: осы күннен бастап бекітілген айлар бар: {sheets}. Жолдың рұқсаттары барлық айларға ортақ. Осы айларды жұмысқа қайтарып, рұқсатты өзгертіңіз де, айларды қайта бекітіңіз; немесе олардан кейінгі күнді таңдаңыз.'),
    (N'err.ECR-ACCS-0403.rowPermitApprovedMonthsAndHidden', N'ru', N'Разрешения строки нельзя изменить: с этой даты есть утверждённые месяцы: {sheets}. Есть и другие утверждённые месяцы, которых вы не видите. Разрешения строки общие для всех месяцев. Обратитесь к владельцу проекта, чтобы вернуть все эти месяцы в работу; или выберите более позднюю дату.'),
    (N'err.ECR-ACCS-0403.rowPermitApprovedMonthsAndHidden', N'kz', N'Жолдың рұқсаттарын өзгертуге болмайды: осы күннен бастап бекітілген айлар бар: {sheets}. Сіз көрмейтін басқа да бекітілген айлар бар. Жолдың рұқсаттары барлық айларға ортақ. Осы айлардың бәрін жұмысқа қайтару үшін жоба иесіне хабарласыңыз; немесе кейінірек күнді таңдаңыз.'),
    (N'err.ECR-ACCS-0403.rowPermitHiddenMonths', N'ru', N'Разрешения строки нельзя изменить: с этой даты есть утверждённые месяцы, которых вы не видите. Разрешения строки общие для всех месяцев. Обратитесь к владельцу проекта, чтобы вернуть эти месяцы в работу; или выберите более позднюю дату.'),
    (N'err.ECR-ACCS-0403.rowPermitHiddenMonths', N'kz', N'Жолдың рұқсаттарын өзгертуге болмайды: осы күннен бастап сіз көрмейтін бекітілген айлар бар. Жолдың рұқсаттары барлық айларға ортақ. Осы айларды жұмысқа қайтару үшін жоба иесіне хабарласыңыз; немесе кейінірек күнді таңдаңыз.'),
    (N'err.ECR-ACCS-0403.rowPermitUndoApprovedMonths', N'ru', N'Последнее разрешение строки нельзя убрать: с даты его начала есть утверждённые месяцы: {sheets}. Разрешения строки общие для всех месяцев. Верните эти месяцы в работу, уберите разрешение и утвердите месяцы снова.'),
    (N'err.ECR-ACCS-0403.rowPermitUndoApprovedMonths', N'kz', N'Жолдың соңғы рұқсатын алып тастауға болмайды: ол басталған күннен бастап бекітілген айлар бар: {sheets}. Жолдың рұқсаттары барлық айларға ортақ. Осы айларды жұмысқа қайтарып, рұқсатты алып тастаңыз да, айларды қайта бекітіңіз.'),
    (N'err.ECR-ACCS-0403.rowPermitUndoApprovedMonthsAndHidden', N'ru', N'Последнее разрешение строки нельзя убрать: с даты его начала есть утверждённые месяцы: {sheets}. Есть и другие утверждённые месяцы, которых вы не видите. Разрешения строки общие для всех месяцев. Обратитесь к владельцу проекта, чтобы вернуть все эти месяцы в работу.'),
    (N'err.ECR-ACCS-0403.rowPermitUndoApprovedMonthsAndHidden', N'kz', N'Жолдың соңғы рұқсатын алып тастауға болмайды: ол басталған күннен бастап бекітілген айлар бар: {sheets}. Сіз көрмейтін басқа да бекітілген айлар бар. Жолдың рұқсаттары барлық айларға ортақ. Осы айлардың бәрін жұмысқа қайтару үшін жоба иесіне хабарласыңыз.'),
    (N'err.ECR-ACCS-0403.rowPermitUndoHiddenMonths', N'ru', N'Последнее разрешение строки нельзя убрать: с даты его начала есть утверждённые месяцы, которых вы не видите. Разрешения строки общие для всех месяцев. Обратитесь к владельцу проекта, чтобы вернуть эти месяцы в работу.'),
    (N'err.ECR-ACCS-0403.rowPermitUndoHiddenMonths', N'kz', N'Жолдың соңғы рұқсатын алып тастауға болмайды: ол басталған күннен бастап сіз көрмейтін бекітілген айлар бар. Жолдың рұқсаттары барлық айларға ортақ. Осы айларды жұмысқа қайтару үшін жоба иесіне хабарласыңыз.'),
    (N'documents.migrateRefusalHeaderApproved', N'ru', N'Перенос заменил бы запись в шапке документов, у которых есть утверждённые месяцы. Верните месяцы из списка в работу, перенесите документы и утвердите месяцы снова.'),
    (N'documents.migrateRefusalHeaderApproved', N'kz', N'Көшіру бекітілген айлары бар құжаттардың тақырып бөлігіндегі жазбаны ауыстырар еді. Тізімдегі айларды жұмысқа қайтарып, құжаттарды көшіріңіз де, айларды қайта бекітіңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-ACCS-0403.headerApprovedMonths', N'en', N'The header of the document can''t be changed while months are approved: {sheets}. An approved month shows the data of the header. Return these months to work, change the header, then approve the months again.', 1),
    (N'err.ECR-ACCS-0403.rowPermitApprovedMonths', N'en', N'The permits of the row can''t be changed: from this date on there are approved months: {sheets}. The permits of a row are shared by all months. Return these months to work, change the permit, then approve the months again; or choose a date after them.', 1),
    (N'err.ECR-ACCS-0403.rowPermitApprovedMonthsAndHidden', N'en', N'The permits of the row can''t be changed: from this date on there are approved months: {sheets}. There are also approved months you cannot see. The permits of a row are shared by all months. Ask the project owner to return all these months to work; or choose a later date.', 1),
    (N'err.ECR-ACCS-0403.rowPermitHiddenMonths', N'en', N'The permits of the row can''t be changed: from this date on there are approved months you cannot see. The permits of a row are shared by all months. Ask the project owner to return these months to work; or choose a later date.', 1),
    (N'err.ECR-ACCS-0403.rowPermitUndoApprovedMonths', N'en', N'The last permit of the row can''t be removed: from the date it begins there are approved months: {sheets}. The permits of a row are shared by all months. Return these months to work, remove the permit, then approve the months again.', 1),
    (N'err.ECR-ACCS-0403.rowPermitUndoApprovedMonthsAndHidden', N'en', N'The last permit of the row can''t be removed: from the date it begins there are approved months: {sheets}. There are also approved months you cannot see. The permits of a row are shared by all months. Ask the project owner to return all these months to work.', 1),
    (N'err.ECR-ACCS-0403.rowPermitUndoHiddenMonths', N'en', N'The last permit of the row can''t be removed: from the date it begins there are approved months you cannot see. The permits of a row are shared by all months. Ask the project owner to return these months to work.', 1),
    (N'documents.migrateRefusalHeaderApproved', N'en', N'The move would replace an entry in the header of documents that have approved months. Return the listed months to work, move the documents, then approve the months again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- DOC:header-approved-months -- end of section --
