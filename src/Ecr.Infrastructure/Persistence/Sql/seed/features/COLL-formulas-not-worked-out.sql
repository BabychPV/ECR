-- COLL:formulas-not-worked-out ── ru/kz: the job that works out the formulas of an edit was lost; en - below ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'audit.originLabel.FormulasNotWorkedOut', N'ru', N'Формулы не рассчитаны'),
    (N'audit.originLabel.FormulasNotWorkedOut', N'kz', N'Формулалар есептелмеді'),
    (N'inspector.resultsOutOfDateFormulasHint', N'ru', N'Формулы этого листа не рассчитаны после изменения данных: их расчёт после правки потерян (прерван или завершился ошибкой) или был отдельно пересчитан другой лист, числа которого они читают. Поэтому числа листа за этот период могли остаться прежними. Нажмите «Пересчитать». Если у вас нет права на пересчёт, попросите того, кому доступен для просмотра весь проект, нажать «Пересчитать». Если период утверждён, утверждённое число не изменилось: оно будет рассчитано заново и сверено, когда период вернут в работу.'),
    (N'inspector.resultsOutOfDateFormulasHint', N'kz', N'Деректер өзгергеннен кейін осы парақтың формулалары есептелмеді: түзетуден кейінгі есеп жоғалды (тоқтатылды немесе қатемен аяқталды) немесе сандарын осы формулалар оқитын басқа парақ жеке қайта есептелді. Сондықтан парақтың осы кезеңдегі сандары бұрынғыдай қалуы мүмкін. «Қайта есептеу» батырмасын басыңыз. Қайта есептеу құқығыңыз болмаса, бүкіл жобаны көре алатын адамнан «Қайта есептеу» батырмасын басуды сұраңыз. Кезең бекітілген болса, бекітілген сан өзгерген жоқ: кезең жұмысқа қайтарылғанда ол қайта есептеліп, салыстырылады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- COLL:formulas-not-worked-out ── кінець секції ──
-- COLL:formulas-not-worked-out ── en; ru/kz - above ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'audit.originLabel.FormulasNotWorkedOut', N'en', N'Formulas not calculated', 1),
    (N'inspector.resultsOutOfDateFormulasHint', N'en', N'The formulas of this sheet were not calculated after the data changed: their calculation after an edit was lost (it was stopped or it failed), or another sheet whose numbers they read was recalculated alone. So the numbers of this sheet for this period may still be the old ones. Press Recalculate. If you have no right to recalculate, ask someone who may view the whole project to press Recalculate. If the period is approved, the approved number has not changed: it is calculated again and compared when the period is returned to work.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:formulas-not-worked-out ── кінець секції ──

-- COLL:formulas-not-worked-out ── the hint names the second cause: another sheet was recalculated alone ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'inspector.resultsOutOfDateFormulasHint', N'en',
     N'The calculation of the formulas after an edit was lost (it was stopped or it failed), so the numbers of this sheet for this month may still be the old ones. Press Recalculate. If the month is approved, the approved number has not changed: it is calculated again and compared when the month is returned to work.',
     N'The formulas of this sheet were not calculated after the data changed: their calculation after an edit was lost (it was stopped or it failed), or another sheet whose numbers they read was recalculated alone. So the numbers of this sheet for this period may still be the old ones. Press Recalculate. If you have no right to recalculate, ask someone who may view the whole project to press Recalculate. If the period is approved, the approved number has not changed: it is calculated again and compared when the period is returned to work.'),
    (N'inspector.resultsOutOfDateFormulasHint', N'ru',
     N'Расчёт формул после правки потерян (прерван или завершился ошибкой), поэтому числа листа за этот месяц могли остаться прежними. Нажмите «Пересчитать». Если месяц утверждён, утверждённое число не изменилось: оно будет рассчитано заново и сверено, когда месяц вернут в работу.',
     N'Формулы этого листа не рассчитаны после изменения данных: их расчёт после правки потерян (прерван или завершился ошибкой) или был отдельно пересчитан другой лист, числа которого они читают. Поэтому числа листа за этот период могли остаться прежними. Нажмите «Пересчитать». Если у вас нет права на пересчёт, попросите того, кому доступен для просмотра весь проект, нажать «Пересчитать». Если период утверждён, утверждённое число не изменилось: оно будет рассчитано заново и сверено, когда период вернут в работу.'),
    (N'inspector.resultsOutOfDateFormulasHint', N'kz',
     N'Түзетуден кейінгі формулалар есебі жоғалды (тоқтатылды немесе қатемен аяқталды), сондықтан парақтың осы айдағы сандары бұрынғыдай қалуы мүмкін. «Қайта есептеу» батырмасын басыңыз. Ай бекітілген болса, бекітілген сан өзгерген жоқ: ай жұмысқа қайтарылғанда ол қайта есептеліп, салыстырылады.',
     N'Деректер өзгергеннен кейін осы парақтың формулалары есептелмеді: түзетуден кейінгі есеп жоғалды (тоқтатылды немесе қатемен аяқталды) немесе сандарын осы формулалар оқитын басқа парақ жеке қайта есептелді. Сондықтан парақтың осы кезеңдегі сандары бұрынғыдай қалуы мүмкін. «Қайта есептеу» батырмасын басыңыз. Қайта есептеу құқығыңыз болмаса, бүкіл жобаны көре алатын адамнан «Қайта есептеу» батырмасын басуды сұраңыз. Кезең бекітілген болса, бекітілген сан өзгерген жоқ: кезең жұмысқа қайтарылғанда ол қайта есептеліп, салыстырылады.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- COLL:formulas-not-worked-out ── кінець секції ──
