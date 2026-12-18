-- PIB:grid-marking ── ru/kz: D-603 крок 7 — позначка «PI» у сітці, ручне значення замість PI, повернення; власна порція ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.pi.agg.Sum', N'ru', N'сумма'),
    (N'grid.pi.agg.Sum', N'kz', N'қосынды'),
    (N'grid.pi.agg.Avg', N'ru', N'среднее'),
    (N'grid.pi.agg.Avg', N'kz', N'орташа'),
    (N'grid.pi.agg.Min', N'ru', N'минимум'),
    (N'grid.pi.agg.Min', N'kz', N'минимум'),
    (N'grid.pi.agg.Max', N'ru', N'максимум'),
    (N'grid.pi.agg.Max', N'kz', N'максимум'),
    (N'grid.pi.agg.Last', N'ru', N'последнее значение'),
    (N'grid.pi.agg.Last', N'kz', N'соңғы мән'),
    (N'grid.pi.agg.First', N'ru', N'первое значение'),
    (N'grid.pi.agg.First', N'kz', N'бірінші мән'),
    (N'grid.pi.agg.TimeWeightedAvg', N'ru', N'средневзвешенное по времени'),
    (N'grid.pi.agg.TimeWeightedAvg', N'kz', N'уақыт бойынша өлшенген орташа'),
    (N'grid.pi.agg.TimeIntegral', N'ru', N'интеграл по времени'),
    (N'grid.pi.agg.TimeIntegral', N'kz', N'уақыт бойынша интеграл'),
    (N'grid.pi.hint', N'ru', N'Значение из PI: {value} ({aggregation}, промежуток {from} – {to}, обновлено {when}).'),
    (N'grid.pi.hint', N'kz', N'PI мәні: {value} ({aggregation}, аралық {from} – {to}, жаңартылды {when}).'),
    (N'grid.pi.hintNoValue', N'ru', N'Привязано к PI ({aggregation}); значения PI ещё нет.'),
    (N'grid.pi.hintNoValue', N'kz', N'PI-ге байланған ({aggregation}); PI мәні әлі жоқ.'),
    (N'grid.pi.coverage', N'ru', N'Покрытие: {percent}%.'),
    (N'grid.pi.coverage', N'kz', N'Қамту: {percent}%.'),
    (N'grid.pi.manualHint', N'ru', N'Ручное значение вместо PI: {reason}, {author}, {when}.'),
    (N'grid.pi.manualHint', N'kz', N'PI орнына қолмен енгізілген мән: {reason}, {author}, {when}.'),
    (N'grid.pi.overridableHint', N'ru', N'Значение из PI. Можно заменить ручным значением (нужна причина).'),
    (N'grid.pi.overridableHint', N'kz', N'PI мәні. Қолмен енгізілген мәнмен ауыстыруға болады (себеп қажет).'),
    (N'grid.pi.restore', N'ru', N'Вернуть значение из PI'),
    (N'grid.pi.restore', N'kz', N'PI мәнін қайтару'),
    (N'grid.pi.restoreMany', N'ru', N'Вернуть значение из PI ({count})'),
    (N'grid.pi.restoreMany', N'kz', N'PI мәнін қайтару ({count})'),
    (N'grid.pi.restoreMixed', N'ru', N'Вернуть вычисленные значения ({count})'),
    (N'grid.pi.restoreMixed', N'kz', N'Есептелген мәндерді қайтару ({count})'),
    (N'grid.pi.restoreOnly', N'ru', N'Привязка к PI больше не допускает ручных значений. Можно только вернуть значение из PI (Delete).'),
    (N'grid.pi.restoreOnly', N'kz', N'PI байланысы енді қолмен енгізілген мәнге рұқсат бермейді. Тек PI мәнін қайтаруға болады (Delete).'),
    (N'grid.pi.dialogTitle', N'ru', N'Ручное значение вместо PI'),
    (N'grid.pi.dialogTitle', N'kz', N'PI орнына қолмен енгізілген мән'),
    (N'grid.pi.dialogTitleMixed', N'ru', N'Ручное значение вместо вычисленного'),
    (N'grid.pi.dialogTitleMixed', N'kz', N'Есептелген мәннің орнына қолмен енгізілген мән'),
    (N'grid.pi.dialogBody', N'ru', N'Обновления из PI больше не изменят эту ячейку, ваше значение останется. Чтобы вернуть значение из PI, удалите значение.'),
    (N'grid.pi.dialogBody', N'kz', N'PI жаңартулары бұл ұяшықты енді өзгертпейді, мәніңіз сақталады. PI мәнін қайтару үшін мәнді өшіріңіз.'),
    (N'grid.pi.dialogBodyMany', N'ru', N'Обновления из PI больше не изменят ячеек: {count}; одна причина — для всех. Чтобы вернуть значение из PI, удалите значение.'),
    (N'grid.pi.dialogBodyMany', N'kz', N'PI жаңартулары енді {count} ұяшықты өзгертпейді; себеп барлығына ортақ. PI мәнін қайтару үшін мәнді өшіріңіз.'),
    (N'grid.pi.dialogBodyMixed', N'ru', N'Формулы и PI больше не изменят ячеек: {count}; одна причина — для всех. Чтобы вернуть вычисленное значение, удалите значение.'),
    (N'grid.pi.dialogBodyMixed', N'kz', N'Формулалар мен PI енді {count} ұяшықты өзгертпейді; себеп барлығына ортақ. Есептелген мәнді қайтару үшін мәнді өшіріңіз.'),
    (N'grid.legend.pi', N'ru', N'PI — значение из PI; меняется при обновлении данных PI'),
    (N'grid.legend.pi', N'kz', N'PI — PI мәні; PI деректері жаңарғанда өзгереді'),
    (N'grid.legend.piManual', N'ru', N'✎PI — ручное значение вместо PI; обновления PI его не меняют'),
    (N'grid.legend.piManual', N'kz', N'✎PI — PI орнына қолмен енгізілген мән; PI жаңартулары оны өзгертпейді')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PIB:grid-marking ── кінець секції ──
-- PIB:grid-marking ── en: D-603 крок 7 — позначка «PI» у сітці, ручне значення замість PI, повернення; ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.pi.agg.Sum', N'en', N'sum', 1),
    (N'grid.pi.agg.Avg', N'en', N'average', 1),
    (N'grid.pi.agg.Min', N'en', N'minimum', 1),
    (N'grid.pi.agg.Max', N'en', N'maximum', 1),
    (N'grid.pi.agg.Last', N'en', N'last value', 1),
    (N'grid.pi.agg.First', N'en', N'first value', 1),
    (N'grid.pi.agg.TimeWeightedAvg', N'en', N'time-weighted average', 1),
    (N'grid.pi.agg.TimeIntegral', N'en', N'time integral', 1),
    (N'grid.pi.hint', N'en', N'Value from PI: {value} ({aggregation}, interval {from} – {to}, updated {when}).', 1),
    (N'grid.pi.hintNoValue', N'en', N'Bound to PI ({aggregation}); there is no PI value yet.', 1),
    (N'grid.pi.coverage', N'en', N'Coverage: {percent}%.', 1),
    (N'grid.pi.manualHint', N'en', N'Manual value instead of PI: {reason}, {author}, {when}.', 1),
    (N'grid.pi.overridableHint', N'en', N'Value from PI. You can replace it with a manual value (a reason is required).', 1),
    (N'grid.pi.restore', N'en', N'Restore PI value', 1),
    (N'grid.pi.restoreMany', N'en', N'Restore PI value ({count})', 1),
    (N'grid.pi.restoreMixed', N'en', N'Restore calculated values ({count})', 1),
    (N'grid.pi.restoreOnly', N'en', N'This PI binding no longer allows manual values. You can only restore the PI value (Delete).', 1),
    (N'grid.pi.dialogTitle', N'en', N'Manual value instead of PI', 1),
    (N'grid.pi.dialogTitleMixed', N'en', N'Manual value instead of the calculated value', 1),
    (N'grid.pi.dialogBody', N'en', N'PI updates will no longer change this cell; your value stays. To restore the PI value, delete the value.', 1),
    (N'grid.pi.dialogBodyMany', N'en', N'PI updates will no longer change {count} cells; one reason applies to all of them. To restore the PI value, delete the value.', 1),
    (N'grid.pi.dialogBodyMixed', N'en', N'Formulas and PI will no longer change {count} cells; one reason applies to all of them. To restore the calculated value, delete the value.', 1),
    (N'grid.legend.pi', N'en', N'PI — value from PI; changes when PI data is updated', 1),
    (N'grid.legend.piManual', N'en', N'✎PI — manual value instead of PI; PI updates do not change it', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PIB:grid-marking ── кінець секції ──
