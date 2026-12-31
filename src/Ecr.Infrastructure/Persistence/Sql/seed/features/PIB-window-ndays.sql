-- PIB:window-ndays ── ru/kz: D-603 — вікно комірки «N днів до кінця місяця» (N 1..28, окремо для початку й кінця) ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'piBinding.window.startDaysBeforeEnd', N'ru', N'Начало: за сколько дней до конца предыдущего месяца'),
    (N'piBinding.window.startDaysBeforeEnd', N'kz', N'Басы: алдыңғы айдың соңына неше күн қалғанда'),
    (N'piBinding.window.endDaysBeforeEnd', N'ru', N'Конец (не включая): за сколько дней до конца месяца'),
    (N'piBinding.window.endDaysBeforeEnd', N'kz', N'Соңы (қоспағанда): ай соңына неше күн қалғанда'),
    (N'piBinding.window.monthEndSummary', N'ru', N'С {start} дн. до конца предыдущего месяца до {end} дн. до конца текущего'),
    (N'piBinding.window.monthEndSummary', N'kz', N'Алдыңғы айдың соңына {start} күн қалғаннан ағымдағы айдың соңына {end} күн қалғанға дейін')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PIB:window-ndays ── кінець секції ──

-- PIB:window-ndays ── en: ті самі ключі; ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'piBinding.window.startDaysBeforeEnd', N'en', N'Start: days before the end of the previous month', 1),
    (N'piBinding.window.endDaysBeforeEnd', N'en', N'End (exclusive): days before the end of the month', 1),
    (N'piBinding.window.monthEndSummary', N'en', N'From {start} {start|day|days} before the end of the previous month to {end} {end|day|days} before the end of the current one', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PIB:window-ndays ── кінець секції ──

-- PIB:window-ndays ── змінені тексти наявних ключів (нове значення стоїть і в джерелі MERGE, PIB-binding-modal.sql; епілог оновлює, лише поки в базі старе) ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'piBinding.window.monthEndOption', N'ru',
     N'Закрывается за день до конца месяца',
     N'За N дней до конца месяца'),
    (N'piBinding.window.monthEndOption', N'kz',
     N'Ай соңына бір күн қалғанда жабылады',
     N'Ай соңына N күн қалғанда'),
    (N'piBinding.window.monthEndOption', N'en',
     N'Closes a day before month end',
     N'N days before month end'),
    (N'piBinding.window.monthEnd', N'ru',
     N'С последнего дня предыдущего месяца до последнего дня текущего (не включая его).',
     N'Каждая граница — полночь за N дней до конца своего месяца: начало — в предыдущем месяце, конец (не включая) — в текущем. N = 1 — последний день месяца.'),
    (N'piBinding.window.monthEnd', N'kz',
     N'Алдыңғы айдың соңғы күнінен ағымдағы айдың соңғы күніне дейін (оны қоспағанда).',
     N'Әр шекара — өз айының соңына N күн қалғандағы түн ортасы: басы — алдыңғы айда, соңы (қоспағанда) — ағымдағы айда. N = 1 — айдың соңғы күні.'),
    (N'piBinding.window.monthEnd', N'en',
     N'From the last day of the previous month up to (not including) the last day of the current month.',
     N'Each boundary is midnight N days before the end of its month: the start in the previous month, the end (not included) in the current one. N = 1 is the last day of the month.'),
    (N'piBinding.window.startDay', N'ru',
     N'Начало: день (0 — последний)',
     N'Начало: день (0 — последний, −k — за k дней до последнего)'),
    (N'piBinding.window.startDay', N'kz',
     N'Басы: күн (0 — соңғы)',
     N'Басы: күн (0 — соңғы, −k — соңғысынан k күн бұрын)'),
    (N'piBinding.window.startDay', N'en',
     N'Start: day (0 — last)',
     N'Start: day (0 — last, −k — k days before the last)'),
    (N'piBinding.window.endDay', N'ru',
     N'Конец (не включая): день (0 — последний)',
     N'Конец (не включая): день (0 — последний, −k — за k дней до последнего)'),
    (N'piBinding.window.endDay', N'kz',
     N'Соңы (қоспағанда): күн (0 — соңғы)',
     N'Соңы (қоспағанда): күн (0 — соңғы, −k — соңғысынан k күн бұрын)'),
    (N'piBinding.window.endDay', N'en',
     N'End (exclusive): day (0 — last)',
     N'End (exclusive): day (0 — last, −k — k days before the last)')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- PIB:window-ndays ── кінець секції ──
