-- SEC:document-owner ── en: права режиму власника документа (✎ 30.11, P-1129-ACCESS-A/-SUPER); ru/kz — порцією нижче ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'permission.Document.ViewAll',    N'en', N'See all documents of the project (owner mode)', 1),
    (N'permission.Document.ApproveAny', N'en', N'Approve data of any document (owner mode)', 1),
    -- ✎ 30.11 (3b, AC-7): ліміт документів шаблону на проєкт (HSE401 = 3).
    (N'err.ECR-DOC-4092.documentLimitReached', N'en', N'This project already has {limit} documents of this template — the template limit per project. Open an existing document.', 1),
    -- ✎ 30.11 (порція 4): режим доступу, ліміт шаблону, видалення з чужими даними; порція 6 — чат за аркушем.
    (N'err.ECR-PRJ-4091', N'en', N'The document access mode cannot be changed now', 1),
    (N'err.ECR-PRJ-4091.accessModeBusy', N'en', N'Owner mode cannot be turned on yet: submitted sheets — {submittedCount}, parts sent to the owner — {filledCount}, assignments given by someone other than the document owner — {foreignCount}. Finish or remove them first.', 1),
    (N'err.ECR-PRD-0409.projectArchivedAccessMode', N'en', N'The project is archived: its document access mode cannot be changed.', 1),
    (N'err.ECR-REQ-0422.documentAccessModeInvalid', N'en', N'Unknown document access mode.', 1),
    (N'err.ECR-TMPL-0422.documentLimitInvalid', N'en', N'The document limit must be a whole number from 1 to {max}, or empty for no limit.', 1),
    (N'err.ECR-TMPL-0409.documentLimitBelowExisting', N'en', N'A project already has {count} documents of this template, so the limit cannot be {limit}.', 1),
    (N'err.ECR-REQ-0422.discussionSheetRequired', N'en', N'Table {tableCode} is on several sheets: choose the sheet to open its discussion.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- SEC:document-owner ── кінець секції ──
-- SEC:document-owner ── ru/kz: ті самі права; en — порцією вище ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'permission.Document.ViewAll',    N'ru', N'Видеть все документы проекта (режим владельца)'),
    (N'permission.Document.ViewAll',    N'kz', N'Жобаның барлық құжаттарын көру (иесі режимі)'),
    (N'permission.Document.ApproveAny', N'ru', N'Утверждать данные любого документа (режим владельца)'),
    (N'permission.Document.ApproveAny', N'kz', N'Кез келген құжаттың деректерін бекіту (иесі режимі)'),
    (N'err.ECR-DOC-4092.documentLimitReached', N'ru', N'В этом проекте уже {limit} документа(ов) этого шаблона — это предел шаблона на проект. Откройте существующий документ.'),
    (N'err.ECR-DOC-4092.documentLimitReached', N'kz', N'Бұл жобада осы үлгінің {limit} құжаты бар — бұл үлгінің жобаға шегі. Бар құжатты ашыңыз.'),
    (N'err.ECR-PRJ-4091', N'ru', N'Сейчас режим доступа к документам изменить нельзя'),
    (N'err.ECR-PRJ-4091', N'kz', N'Қазір құжаттарға қол жеткізу режимін өзгертуге болмайды'),
    (N'err.ECR-PRJ-4091.accessModeBusy', N'ru', N'Режим владельца пока включить нельзя: поданных листов — {submittedCount}, частей, отправленных владельцу, — {filledCount}, назначений не от владельца документа — {foreignCount}. Сначала завершите или снимите их.'),
    (N'err.ECR-PRJ-4091.accessModeBusy', N'kz', N'Иесі режимін әзірге қосуға болмайды: ұсынылған парақтар — {submittedCount}, иесіне жіберілген бөліктер — {filledCount}, құжат иесі бермеген тапсырмалар — {foreignCount}. Алдымен оларды аяқтаңыз немесе алып тастаңыз.'),
    (N'err.ECR-PRD-0409.projectArchivedAccessMode', N'ru', N'Проект в архиве: режим доступа к его документам не меняется.'),
    (N'err.ECR-PRD-0409.projectArchivedAccessMode', N'kz', N'Жоба мұрағатталған: құжаттарға қол жеткізу режимі өзгермейді.'),
    (N'err.ECR-REQ-0422.documentAccessModeInvalid', N'ru', N'Неизвестный режим доступа к документам.'),
    (N'err.ECR-REQ-0422.documentAccessModeInvalid', N'kz', N'Құжаттарға қол жеткізудің белгісіз режимі.'),
    (N'err.ECR-TMPL-0422.documentLimitInvalid', N'ru', N'Предел документов — целое число от 1 до {max} или пусто (без предела).'),
    (N'err.ECR-TMPL-0422.documentLimitInvalid', N'kz', N'Құжаттар шегі — 1-ден {max}-ге дейінгі бүтін сан немесе бос (шексіз).'),
    (N'err.ECR-TMPL-0409.documentLimitBelowExisting', N'ru', N'В проекте уже {count} документа(ов) этого шаблона, поэтому предел не может быть {limit}.'),
    (N'err.ECR-TMPL-0409.documentLimitBelowExisting', N'kz', N'Жобада осы үлгінің {count} құжаты бар, сондықтан шек {limit} бола алмайды.'),
    (N'err.ECR-REQ-0422.discussionSheetRequired', N'ru', N'Таблица {tableCode} есть на нескольких листах: выберите лист, чтобы открыть её обсуждение.'),
    (N'err.ECR-REQ-0422.discussionSheetRequired', N'kz', N'{tableCode} кестесі бірнеше парақта бар: талқылауын ашу үшін парақты таңдаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- SEC:document-owner ── кінець секції ──
