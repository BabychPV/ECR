-- MIMP ── ✎ 17.12 (integ-ms-formulas-api-retire): імпорт пакета методологій v1 (`POST /methodologies/import`,
-- `ImportMethodologyPackageHandler`) прибрано з сервера разом із формульним авторингом; його тексти помилок
-- прибираються з наявних баз (лише поки в базі стоїть саме останнє значення — правку адміністратора не чіпає).
INSERT INTO #UiRemoved ([Key], Lang, OldVal)
SELECT v.[Key], v.Lang, v.OldVal
  FROM (VALUES
    (N'err.ECR-CALC-0409.methodologyImportConflict', N'en', N'The package was not imported: versions that already exist with different content — {count}. Nothing was written; give changed versions a new number.'),
    (N'err.ECR-CALC-0409.methodologyImportConflict', N'ru', N'Пакет не импортирован: версий, которые уже есть с другим содержимым, — {count}. Ничего не записано; дайте изменённым версиям новый номер.'),
    (N'err.ECR-CALC-0409.methodologyImportConflict', N'kz', N'Пакет импортталмады: басқа мазмұнмен бұрыннан бар нұсқалар — {count}. Ештеңе жазылмады; өзгерген нұсқаларға жаңа нөмір беріңіз.'),
    (N'err.ECR-CALC-0422.methodologyImportBlocked', N'en', N'The package was not imported: blockers found — {count}. Nothing was written; see the report.'),
    (N'err.ECR-CALC-0422.methodologyImportBlocked', N'ru', N'Пакет не импортирован: найдено блокеров — {count}. Ничего не записано; см. отчёт.'),
    (N'err.ECR-CALC-0422.methodologyImportBlocked', N'kz', N'Пакет импортталмады: бөгеттер табылды — {count}. Ештеңе жазылмады; есепті қараңыз.'),
    (N'err.ECR-CALC-0422.methodologyImportTimeZone', N'en', N'Unknown time zone {timeZone}: an IANA identifier is required, e.g. Asia/Atyrau.'),
    (N'err.ECR-CALC-0422.methodologyImportTimeZone', N'ru', N'Неизвестный часовой пояс {timeZone}: нужен идентификатор IANA, например Asia/Atyrau.'),
    (N'err.ECR-CALC-0422.methodologyImportTimeZone', N'kz', N'Белгісіз уақыт белдеуі {timeZone}: IANA идентификаторы қажет, мысалы Asia/Atyrau.')
       ) AS v ([Key], Lang, OldVal)
OPTION (RECOMPILE);
GO
-- MIMP ── кінець секції ──
