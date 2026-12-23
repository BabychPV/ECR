-- CALCSUBJ:sync-timeout-msg ── integ-pi-sync-b71 (AC-2): тайм-аут місяця синку потоку — ключ каталогу мовою читача ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'extcalc.syncTimeout.resume', N'en', N'Stream {code}: the month {from}Z..{to}Z was not read within {seconds} s even in parts. Data read earlier is kept; a retry continues from {resume}Z.', 1),
    (N'extcalc.syncTimeout.restart', N'en', N'Stream {code}: the month {from}Z..{to}Z was not read within {seconds} s even in parts. Nothing was written; a retry starts from the first month.', 1),
    (N'extcalc.syncTimeout.whole', N'en', N'Stream {code}: the interval {from}Z..{to}Z was not read within {seconds} s, and the query of this stream cannot be read in parts. Nothing of the interval was written or deleted; the next synchronisation reads it again.', 1),
    (N'extcalc.syncAbandoned.resume', N'en', N'Stream {code}: the month {from}Z..{to}Z was not read within {seconds} s, and the cancelled source read did not finish within {abandon} s, so no new query was opened. Data read earlier is kept; a retry continues from {resume}Z.', 1),
    (N'extcalc.syncBudget.resume', N'en', N'Stream {code}: reading stopped after {minutes} min, the limit for one synchronisation, at the month {from}Z..{to}Z. Data read earlier is kept; a retry continues from {resume}Z.', 1),
    (N'extcalc.syncBudget.restart', N'en', N'Stream {code}: reading stopped after {minutes} min, the limit for one synchronisation, at the month {from}Z..{to}Z. Nothing was written; a retry starts from the first month.', 1),
    (N'extcalc.syncAbandoned.restart', N'en', N'Stream {code}: the month {from}Z..{to}Z was not read within {seconds} s, and the cancelled source read did not finish within {abandon} s, so no new query was opened. Nothing was written; a retry starts from the first month.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'extcalc.syncTimeout.resume', N'ru', N'Поток {code}: месяц {from}Z..{to}Z не прочитан за {seconds} с даже частями. Прочитанное ранее сохранено; повтор продолжит с {resume}Z.'),
    (N'extcalc.syncTimeout.resume', N'kz', N'{code} ағыны: {from}Z..{to}Z айы бөліктермен де {seconds} с ішінде оқылмады. Бұрын оқылғаны сақталды; қайталау {resume}Z бастап жалғасады.'),
    (N'extcalc.syncTimeout.restart', N'ru', N'Поток {code}: месяц {from}Z..{to}Z не прочитан за {seconds} с даже частями. Ничего не записано; повтор начнётся с первого месяца.'),
    (N'extcalc.syncTimeout.restart', N'kz', N'{code} ағыны: {from}Z..{to}Z айы бөліктермен де {seconds} с ішінде оқылмады. Ештеңе жазылмады; қайталау бірінші айдан басталады.'),
    (N'extcalc.syncTimeout.whole', N'ru', N'Поток {code}: интервал {from}Z..{to}Z не прочитан за {seconds} с, а запрос этого потока нельзя читать частями. Из интервала ничего не записано и не удалено; следующая синхронизация прочитает его снова.'),
    (N'extcalc.syncTimeout.whole', N'kz', N'{code} ағыны: {from}Z..{to}Z аралығы {seconds} с ішінде оқылмады, ал бұл ағынның сұрауын бөліктермен оқуға болмайды. Аралықтан ештеңе жазылмады да, жойылмады да; келесі синхрондау оны қайта оқиды.'),
    (N'extcalc.syncAbandoned.resume', N'ru', N'Поток {code}: месяц {from}Z..{to}Z не прочитан за {seconds} с, а отменённое чтение источника не завершилось за {abandon} с — новый запрос не открыт. Прочитанное ранее сохранено; повтор продолжит с {resume}Z.'),
    (N'extcalc.syncAbandoned.resume', N'kz', N'{code} ағыны: {from}Z..{to}Z айы {seconds} с ішінде оқылмады, ал көзден бас тартылған оқу {abandon} с ішінде аяқталмады — жаңа сұрау ашылмады. Бұрын оқылғаны сақталды; қайталау {resume}Z бастап жалғасады.'),
    (N'extcalc.syncBudget.resume', N'ru', N'Поток {code}: чтение остановлено через {minutes} мин (предел одной синхронизации) на месяце {from}Z..{to}Z. Прочитанное ранее сохранено; повтор продолжит с {resume}Z.'),
    (N'extcalc.syncBudget.resume', N'kz', N'{code} ағыны: оқу {minutes} мин өткен соң (бір синхрондау шегі) {from}Z..{to}Z айында тоқтатылды. Бұрын оқылғаны сақталды; қайталау {resume}Z бастап жалғасады.'),
    (N'extcalc.syncBudget.restart', N'ru', N'Поток {code}: чтение остановлено через {minutes} мин (предел одной синхронизации) на месяце {from}Z..{to}Z. Ничего не записано; повтор начнётся с первого месяца.'),
    (N'extcalc.syncBudget.restart', N'kz', N'{code} ағыны: оқу {minutes} мин өткен соң (бір синхрондау шегі) {from}Z..{to}Z айында тоқтатылды. Ештеңе жазылмады; қайталау бірінші айдан басталады.'),
    (N'extcalc.syncAbandoned.restart', N'ru', N'Поток {code}: месяц {from}Z..{to}Z не прочитан за {seconds} с, а отменённое чтение источника не завершилось за {abandon} с — новый запрос не открыт. Ничего не записано; повтор начнётся с первого месяца.'),
    (N'extcalc.syncAbandoned.restart', N'kz', N'{code} ағыны: {from}Z..{to}Z айы {seconds} с ішінде оқылмады, ал көзден бас тартылған оқу {abandon} с ішінде аяқталмады — жаңа сұрау ашылмады. Ештеңе жазылмады; қайталау бірінші айдан басталады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:sync-timeout-msg ── кінець секції ──
