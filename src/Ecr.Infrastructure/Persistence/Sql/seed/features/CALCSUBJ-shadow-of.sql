-- CALCSUBJ:shadow-of ── ru/kz: a stream says itself which calculation it is a shadow of (F198) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'extcalc.shadowOf', N'ru', N'тень расчёта {code}'),
    (N'extcalc.shadowOf', N'kz', N'{code} есебінің көлеңкесі'),
    (N'extcalc.ed.shadowOf', N'ru', N'Тень расчёта'),
    (N'extcalc.ed.shadowOf', N'kz', N'Қай есептің көлеңкесі'),
    (N'extcalc.ed.shadowOfNone', N'ru', N'Нет, обычный поток'),
    (N'extcalc.ed.shadowOfNone', N'kz', N'Жоқ, кәдімгі ағын'),
    (N'extcalc.ed.shadowOfHint', N'ru', N'Выберите расчёт, если этот поток только повторяет его для сравнения чисел. Тени нет в отчётах, экспорте и наборах данных, и её месяцы не согласовываются.'),
    (N'extcalc.ed.shadowOfHint', N'kz', N'Егер бұл ағын есепті тек сандарды салыстыру үшін қайталаса, сол есепті таңдаңыз. Көлеңке есептерде, экспортта және деректер жиындарында болмайды, оның айлары келісілмейді.'),
    (N'err.ECR-CALC-0422.calcSubjectShadowOfItself', N'ru', N'Поток {code} не может быть тенью самого себя. Выберите расчёт, с которым он сравнивается, или оставьте поле пустым.'),
    (N'err.ECR-CALC-0422.calcSubjectShadowOfItself', N'kz', N'{code} ағыны өзінің көлеңкесі бола алмайды. Ол салыстырылатын есепті таңдаңыз немесе өрісті бос қалдырыңыз.'),
    (N'err.ECR-CALC-0422.calcSubjectShadowOfShadow', N'ru', N'{other} сам является тенью другого расчёта, а у тени не бывает тени. Выберите расчёт, с которым сравнивается {other}.'),
    (N'err.ECR-CALC-0422.calcSubjectShadowOfShadow', N'kz', N'{other} өзі басқа есептің көлеңкесі, ал көлеңкенің көлеңкесі болмайды. {other} салыстырылатын есепті таңдаңыз.'),
    (N'err.ECR-CALC-0422.calcSubjectShadowHasShadow', N'ru', N'У потока {code} уже есть своя тень, {other}, а у тени не бывает тени. Сначала очистите поле «Тень расчёта» у {other}, затем сохраните этот поток.'),
    (N'err.ECR-CALC-0422.calcSubjectShadowHasShadow', N'kz', N'{code} ағынының өз көлеңкесі бар: {other}, ал көлеңкенің көлеңкесі болмайды. Алдымен {other} ағынында «Қай есептің көлеңкесі» өрісін тазалаңыз, содан кейін осы ағынды сақтаңыз.'),
    (N'err.ECR-CALC-0422.calcSubjectShadowBaseMissing', N'ru', N'Выбранного расчёта больше нет или он удалён. Выберите другой или оставьте поле пустым.'),
    (N'err.ECR-CALC-0422.calcSubjectShadowBaseMissing', N'kz', N'Таңдалған есеп енді жоқ немесе жойылған. Басқасын таңдаңыз немесе өрісті бос қалдырыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:shadow-of ── кінець секції ──

-- CALCSUBJ:shadow-of ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'extcalc.shadowOf', N'en', N'shadow of {code}', 1),
    (N'extcalc.ed.shadowOf', N'en', N'Shadow of', 1),
    (N'extcalc.ed.shadowOfNone', N'en', N'No, an ordinary stream', 1),
    (N'extcalc.ed.shadowOfHint', N'en', N'Choose a calculation if this stream only repeats it to compare the numbers. A shadow is not in reports, exports and datasets, and its months are not approved.', 1),
    (N'err.ECR-CALC-0422.calcSubjectShadowOfItself', N'en', N'Stream {code} cannot be a shadow of itself. Choose the calculation it is compared with, or leave the field empty.', 1),
    (N'err.ECR-CALC-0422.calcSubjectShadowOfShadow', N'en', N'{other} is itself a shadow of another calculation, and a shadow has no shadow. Choose the calculation that {other} is compared with.', 1),
    (N'err.ECR-CALC-0422.calcSubjectShadowHasShadow', N'en', N'Stream {code} has a shadow itself, {other}, and a shadow has no shadow. First clear "Shadow of" in {other}, then save this stream.', 1),
    (N'err.ECR-CALC-0422.calcSubjectShadowBaseMissing', N'en', N'The chosen calculation does not exist any more or is deleted. Choose another one, or leave the field empty.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:shadow-of ── кінець секції ──

-- CALCSUBJ:shadow-of ── the refusal names the calculation; existing databases get it below ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'err.ECR-CALC-0409.calcSubjectShadowNotApprovable', N'en',
     N'Calculation {code} is a PI shadow stream for the parity check: its periods are not approved.',
     N'Calculation {code} is a shadow of {shadowOf}: it only compares the numbers, so its months are not approved. Approve the month of {shadowOf}.'),
    (N'err.ECR-CALC-0409.calcSubjectShadowNotApprovable', N'ru',
     N'Расчёт {code} — теневой поток PI для сверки паритета: его периоды не согласовываются.',
     N'Расчёт {code} — тень расчёта {shadowOf}: он нужен только для сравнения чисел, поэтому его месяцы не согласовываются. Согласуйте месяц расчёта {shadowOf}.'),
    (N'err.ECR-CALC-0409.calcSubjectShadowNotApprovable', N'kz',
     N'{code} есебі — паритетті салыстыруға арналған PI көлеңкелі ағыны: оның кезеңдері келісілмейді.',
     N'{code} есебі — {shadowOf} есебінің көлеңкесі: ол тек сандарды салыстыру үшін керек, сондықтан оның айлары келісілмейді. {shadowOf} есебінің айын келісіңіз.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:shadow-of ── кінець секції ──
