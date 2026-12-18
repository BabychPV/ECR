-- PIB:cell-source-view ── ru/kz: D-603 крок 6/9 — «Звідки це значення» для комірки, прив'язаної до PI; власна порція ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'cellSource.binding', N'ru', N'Привязка к PI'),
    (N'cellSource.binding', N'kz', N'PI-ге байланыс'),
    (N'cellSource.bindingWindow', N'ru', N'Промежуток: {from} – {to}'),
    (N'cellSource.bindingWindow', N'kz', N'Аралық: {from} – {to}'),
    (N'cellSource.bindingStep', N'ru', N'ступенчатый ряд'),
    (N'cellSource.bindingStep', N'kz', N'сатылы қатар'),
    (N'cellSource.piValue', N'ru', N'Значение PI'),
    (N'cellSource.piValue', N'kz', N'PI мәні'),
    (N'cellSource.piNotFolded', N'ru', N'Ещё не свёрнуто: синхронизация не обработала это окно.'),
    (N'cellSource.piNotFolded', N'kz', N'Әлі жинақталмаған: синхрондау бұл терезені өңдемеді.'),
    (N'cellSource.piCoverage', N'ru', N'Покрытие {percent}%, точек: {points}'),
    (N'cellSource.piCoverage', N'kz', N'Қамту {percent}%, нүктелер: {points}'),
    (N'cellSource.cellValue', N'ru', N'Значение в ячейке'),
    (N'cellSource.cellValue', N'kz', N'Ұяшықтағы мән'),
    (N'cellSource.manualOverride', N'ru', N'Ручное значение вместо PI'),
    (N'cellSource.manualOverride', N'kz', N'PI орнына қолмен енгізілген мән'),
    (N'cellSource.overrideReason', N'ru', N'Причина ручного значения'),
    (N'cellSource.overrideReason', N'kz', N'Қолмен енгізілген мәннің себебі'),
    (N'cellSource.overrideBy', N'ru', N'Кто и когда'),
    (N'cellSource.overrideBy', N'kz', N'Кім және қашан'),
    (N'cellSource.rangeFrom', N'ru', N'С (UTC)'),
    (N'cellSource.rangeFrom', N'kz', N'Бастап (UTC)'),
    (N'cellSource.rangeTo', N'ru', N'По, включительно (UTC)'),
    (N'cellSource.rangeTo', N'kz', N'Дейін, қоса алғанда (UTC)'),
    (N'cellSource.rangeApply', N'ru', N'Показать'),
    (N'cellSource.rangeApply', N'kz', N'Көрсету'),
    (N'cellSource.rangeReset', N'ru', N'Вернуть окно ячейки'),
    (N'cellSource.rangeReset', N'kz', N'Ұяшық терезесіне оралу'),
    (N'cellSource.rangeHint', N'ru', N'Другой диапазон точек этого тега, до {maxDays} дней. Значение по правилу по-прежнему считается за окно ячейки.'),
    (N'cellSource.rangeHint', N'kz', N'Осы тегтің нүктелерінің басқа ауқымы, {maxDays} күнге дейін. Ереже бойынша мән бұрынғыдай ұяшық терезесі бойынша есептеледі.'),
    (N'cellSource.openInPiData', N'ru', N'Открыть в «Данных из PI»'),
    (N'cellSource.openInPiData', N'kz', N'«PI деректері» бөлімінде ашу'),
    (N'err.ECR-REQ-0422.cellSourceRangeBounds', N'ru', N'Нужны обе границы диапазона: from и to.'),
    (N'err.ECR-REQ-0422.cellSourceRangeBounds', N'kz', N'Ауқымның екі шегі де қажет: from және to.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PIB:cell-source-view ── кінець секції ──
-- PIB:cell-source-view ── en: D-603 крок 6/9 — прив'язка комірки в «Звідки це значення», довільний діапазон; ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'cellSource.binding', N'en', N'PI binding', 1),
    (N'cellSource.bindingWindow', N'en', N'Window: {from} – {to}', 1),
    (N'cellSource.bindingStep', N'en', N'step series', 1),
    (N'cellSource.piValue', N'en', N'PI value', 1),
    (N'cellSource.piNotFolded', N'en', N'Not folded yet: the sync has not processed this window.', 1),
    (N'cellSource.piCoverage', N'en', N'Coverage {percent}%, points: {points}', 1),
    (N'cellSource.cellValue', N'en', N'Value in the cell', 1),
    (N'cellSource.manualOverride', N'en', N'Manual value instead of PI', 1),
    (N'cellSource.overrideReason', N'en', N'Reason for the manual value', 1),
    (N'cellSource.overrideBy', N'en', N'Set by', 1),
    (N'cellSource.rangeFrom', N'en', N'From (UTC)', 1),
    (N'cellSource.rangeTo', N'en', N'To, inclusive (UTC)', 1),
    (N'cellSource.rangeApply', N'en', N'Show', 1),
    (N'cellSource.rangeReset', N'en', N'Back to the cell window', 1),
    (N'cellSource.rangeHint', N'en', N'Another range of points for this tag, up to {maxDays} days. The value by rule is still computed over the cell window.', 1),
    (N'cellSource.openInPiData', N'en', N'Open in PI data', 1),
    (N'err.ECR-REQ-0422.cellSourceRangeBounds', N'en', N'Both bounds of the range are required: from and to.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PIB:cell-source-view ── кінець секції ──
