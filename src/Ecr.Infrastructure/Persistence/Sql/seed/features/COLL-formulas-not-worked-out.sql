-- COLL:formulas-not-worked-out ── ru/kz: the job that works out the formulas of an edit was lost; en - below ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'audit.originLabel.FormulasNotWorkedOut', N'ru', N'Формулы не рассчитаны'),
    (N'audit.originLabel.FormulasNotWorkedOut', N'kz', N'Формулалар есептелмеді'),
    (N'inspector.resultsOutOfDateFormulasHint', N'ru', N'После правки формулы листа за этот месяц не рассчитались (расчёт прерван или завершился ошибкой), поэтому числа могли остаться прежними. После следующей правки месяц пересчитается сам. Если отметка остаётся, пересчитайте месяц кнопкой «Пересчитать». Утверждённый месяц сохраняет свои числа, пока его не вернут в работу.'),
    (N'inspector.resultsOutOfDateFormulasHint', N'kz', N'Түзетуден кейін парақтың осы айдағы формулалары есептелмеді (есептеу тоқтатылды немесе қатемен аяқталды), сондықтан сандар бұрынғыдай қалуы мүмкін. Келесі түзетуден кейін ай өзі қайта есептеледі. Белгі қалып қойса, айды «Қайта есептеу» батырмасымен қайта есептеңіз. Бекітілген ай жұмысқа қайтарылғанша өз сандарын сақтайды.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- COLL:formulas-not-worked-out ── кінець секції ──
-- COLL:formulas-not-worked-out ── en; ru/kz - above ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'audit.originLabel.FormulasNotWorkedOut', N'en', N'Formulas not calculated', 1),
    (N'inspector.resultsOutOfDateFormulasHint', N'en', N'After an edit the formulas of this sheet were not calculated for this month (the calculation was stopped or failed), so its numbers may still be the old ones. The month is recalculated after the next edit. If the mark stays, recalculate the month with the Recalculate button. An approved month keeps its numbers until it is returned to work.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:formulas-not-worked-out ── кінець секції ──
