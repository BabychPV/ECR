-- MIGR:month-link -- ru/kz: move of documents to another template version, month columns by the links of the template (kz to be checked)
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-SCHM-0422.migrateMonthLinkConflict', N'ru', N'Ничего не перенесено. Столбцы {first} и {second} претендуют на один и тот же месяц {month} имени {name}, поэтому система не может определить, куда относится значение. Опубликуйте новую версию шаблона, в которой это имя и месяц есть только у одного столбца (связи месяцев таблицы), и переносите документы на неё. Всего таких пар: {conflictCount}.'),
    (N'err.ECR-SCHM-0422.migrateMonthLinkConflict', N'kz', N'Ештеңе көшірілген жоқ. {first} және {second} бағандары {name} атауының бір ғана {month} айына таласады, сондықтан жүйе мәннің қайда тиесілі екенін анықтай алмайды. Бұл атау мен ай тек бір бағанда болатын үлгінің жаңа нұсқасын жариялаңыз (кестенің ай байланыстары), содан кейін құжаттарды соған көшіріңіз. Мұндай жұптар барлығы: {conflictCount}.'),
    (N'documents.migrateRefusalMonthLinkConflict', N'ru', N'Два столбца претендуют на один и тот же месяц одного имени: они названы в списке ниже. Оставьте имя и месяц у одного столбца в новой версии шаблона.'),
    (N'documents.migrateRefusalMonthLinkConflict', N'kz', N'Екі баған бір атаудың бір айына таласады: олар төмендегі тізімде аталған. Үлгінің жаңа нұсқасында атау мен айды бір бағанда қалдырыңыз.'),
    (N'documents.migrateKindMonthLinkConflict', N'ru', N'Два столбца, одно имя и месяц'),
    (N'documents.migrateKindMonthLinkConflict', N'kz', N'Екі баған, бір атау және ай'),
    (N'documents.migrateKindTakenByCode', N'ru', N'Переносится по коду столбца; в новой версии он связан с другим именем'),
    (N'documents.migrateKindTakenByCode', N'kz', N'Баған коды бойынша көшіріледі; жаңа нұсқада ол басқа атаумен байланысқан')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- MIGR:month-link -- end

-- MIGR:month-link -- en
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-SCHM-0422.migrateMonthLinkConflict', N'en', N'Nothing was moved. Columns {first} and {second} claim the same month {month} of the name {name}, so the system cannot tell where the value belongs. Publish a new template version in which only one column has this name and month (month links of the table), then move the documents to it. Such pairs in total: {conflictCount}.', 1),
    (N'documents.migrateRefusalMonthLinkConflict', N'en', N'Two columns claim the same month of the same name: they are named in the list below. Leave the name and month on one column in a new template version.', 1),
    (N'documents.migrateKindMonthLinkConflict', N'en', N'Two columns, one name and month', 1),
    (N'documents.migrateKindTakenByCode', N'en', N'Moved by the column code; the new version links it to another name', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- MIGR:month-link -- end
