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
    (N'err.ECR-CALC-0422.calcSubjectShadowBaseMissing', N'ru', N'Расчёта {other} больше нет или он удалён. Выберите другой или оставьте поле пустым.'),
    (N'err.ECR-CALC-0422.calcSubjectShadowBaseMissing', N'kz', N'{other} есебі енді жоқ немесе жойылған. Басқасын таңдаңыз немесе өрісті бос қалдырыңыз.'),
    (N'err.ECR-CALC-0422.calcSubjectShadowInDataset', N'ru', N'Поток {code} нельзя сделать тенью {other}: его читают опубликованные наборы данных ({datasets}), а у тени нет строк в отчётах, и эти наборы перестали бы работать. Сначала выберите в них {other} и опубликуйте их или выключите их, затем сохраните поток.'),
    (N'err.ECR-CALC-0422.calcSubjectShadowInDataset', N'kz', N'{code} ағынын {other} есебінің көлеңкесі етуге болмайды: оны жарияланған деректер жиындары оқиды ({datasets}), ал көлеңкенің есептерде жолдары болмайды, сондықтан бұл жиындар жұмысын тоқтатар еді. Алдымен оларда {other} есебін таңдап, жариялаңыз немесе оларды өшіріңіз, содан кейін ағынды сақтаңыз.'),
    (N'err.ECR-CALC-0422.calcSubjectShadowHasApproved', N'ru', N'Поток {code} нельзя сделать тенью {other}: у него есть согласованные месяцы ({months}), и они исчезли бы из отчётов. Сначала верните эти месяцы в работу, затем сохраните поток. Если месяц вернуть нельзя (его год закрыт), оставьте этот поток обычным и создайте для сравнения новый.'),
    (N'err.ECR-CALC-0422.calcSubjectShadowHasApproved', N'kz', N'{code} ағынын {other} есебінің көлеңкесі етуге болмайды: оның келісілген айлары бар ({months}), олар есептерден жоғалар еді. Алдымен осы айларды жұмысқа қайтарыңыз, содан кейін ағынды сақтаңыз. Егер айды қайтару мүмкін болмаса (оның жылы жабық), бұл ағынды кәдімгі күйінде қалдырып, салыстыру үшін жаңасын жасаңыз.'),
    (N'err.ECR-CALC-0422.calcSubjectShadowSameApproved', N'ru', N'Поле «Тень расчёта» у {code} нельзя очистить: у него и у {other} согласованы одни и те же месяцы ({months}), и в отчётах они были бы посчитаны дважды. Сначала верните эти месяцы в работу у {code} или у {other}, затем сохраните поток. Если месяц вернуть нельзя (его год закрыт), оставьте поток тенью.'),
    (N'err.ECR-CALC-0422.calcSubjectShadowSameApproved', N'kz', N'{code} ағынында «Қай есептің көлеңкесі» өрісін тазалауға болмайды: онда да, {other} есебінде де бірдей айлар келісілген ({months}), олар есептерде екі рет саналар еді. Алдымен осы айларды {code} ағынында немесе {other} есебінде жұмысқа қайтарыңыз, содан кейін ағынды сақтаңыз. Егер айды қайтару мүмкін болмаса (оның жылы жабық), ағынды көлеңке күйінде қалдырыңыз.'),
    (N'err.ECR-JOB-0409.sourceDeleteShadow', N'ru', N'Удаление заблокировано: есть тени этого расчёта — {list}. Без него они попали бы в отчёты как обычные потоки. Сначала удалите тень (окончательное удаление подождёт, пока она уйдёт из корзины) или очистите у неё поле «Тень расчёта».'),
    (N'err.ECR-JOB-0409.sourceDeleteShadow', N'kz', N'Жою бұғатталды: бұл есептің көлеңкелері бар — {list}. Онсыз олар есептерге кәдімгі ағын ретінде түсер еді. Алдымен көлеңкені жойыңыз (біржола жою ол себеттен кеткенше күтеді) немесе оның «Қай есептің көлеңкесі» өрісін тазалаңыз.'),
    (N'audit.operationLabel.ShadowOf', N'ru', N'Изменено поле «Тень расчёта»'),
    (N'audit.operationLabel.ShadowOf', N'kz', N'«Қай есептің көлеңкесі» өрісі өзгертілді'),
    (N'audit.entityLabel.CalcSubject', N'ru', N'Поток расчёта'),
    (N'audit.entityLabel.CalcSubject', N'kz', N'Есептеу ағыны'),
    (N'rds.check.calcSubjectShadow', N'ru', N'Поток {subject} — тень {base}: он нужен только для сравнения чисел, и наборы данных его не читают. Выберите {base}.'),
    (N'rds.check.calcSubjectShadow', N'kz', N'{subject} ағыны — {base} есебінің көлеңкесі: ол тек сандарды салыстыру үшін керек, деректер жиындары оны оқымайды. {base} есебін таңдаңыз.')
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
    (N'err.ECR-CALC-0422.calcSubjectShadowBaseMissing', N'en', N'Calculation {other} does not exist any more or is deleted. Choose another one, or leave the field empty.', 1),
    (N'err.ECR-CALC-0422.calcSubjectShadowInDataset', N'en', N'Stream {code} cannot become a shadow of {other}: published datasets read it ({datasets}), and a shadow has no rows in the reports, so these datasets would stop working. First choose {other} in them and publish them, or switch them off, then save this stream.', 1),
    (N'err.ECR-CALC-0422.calcSubjectShadowHasApproved', N'en', N'Stream {code} cannot become a shadow of {other}: it has approved months ({months}), and they would disappear from the reports. First return these months to work, then save this stream. If a month cannot be returned (its year is closed), leave this stream ordinary and create a new one for the comparison.', 1),
    (N'err.ECR-CALC-0422.calcSubjectShadowSameApproved', N'en', N'"Shadow of" of {code} cannot be cleared: the same months are approved in it and in {other} ({months}), and the reports would count them twice. First return these months to work in {code} or in {other}, then save this stream. If a month cannot be returned (its year is closed), leave the stream a shadow.', 1),
    (N'err.ECR-JOB-0409.sourceDeleteShadow', N'en', N'Deletion is blocked: this calculation has shadows — {list}. Without it they would get into the reports as ordinary streams. First delete the shadow (the purge waits until it has left the trash), or clear its field "Shadow of".', 1),
    (N'audit.operationLabel.ShadowOf', N'en', N'"Shadow of" changed', 1),
    (N'audit.entityLabel.CalcSubject', N'en', N'Calculation stream', 1),
    (N'rds.check.calcSubjectShadow', N'en', N'Stream {subject} is a shadow of {base}: it only compares the numbers, and datasets do not read it. Choose {base}.', 1)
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
