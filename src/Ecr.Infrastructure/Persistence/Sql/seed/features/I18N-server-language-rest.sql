-- I18N:methodology-parts ── ru/kz назви предметів відмов версії методології (RequireDraft/RequireOwn, AC-1); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'methodology.part.calcModes', N'ru', N'режимы вычисления'),
    (N'methodology.part.calcModes', N'kz', N'есептеу режимдері'),
    (N'methodology.part.scriptText', N'ru', N'текст скрипта'),
    (N'methodology.part.scriptText', N'kz', N'скрипт мәтіні'),
    (N'methodology.part.engine', N'ru', N'движок'),
    (N'methodology.part.engine', N'kz', N'есептеу қозғалтқышы'),
    (N'methodology.part.contentHash', N'ru', N'контрольную сумму'),
    (N'methodology.part.contentHash', N'kz', N'бақылау сомасы'),
    (N'methodology.part.publish', N'ru', N'публикацию'),
    (N'methodology.part.publish', N'kz', N'жариялау'),
    (N'methodology.part.formulaSet', N'ru', N'состав формул'),
    (N'methodology.part.formulaSet', N'kz', N'формулалар құрамы'),
    (N'methodology.part.formulas', N'ru', N'формулы'),
    (N'methodology.part.formulas', N'kz', N'формулалар'),
    (N'methodology.part.constantSet', N'ru', N'состав констант'),
    (N'methodology.part.constantSet', N'kz', N'тұрақтылар құрамы'),
    (N'methodology.part.constants', N'ru', N'константы'),
    (N'methodology.part.constants', N'kz', N'тұрақтылар'),
    (N'methodology.part.ruleSet', N'ru', N'состав правил'),
    (N'methodology.part.ruleSet', N'kz', N'ережелер құрамы'),
    (N'methodology.part.rules', N'ru', N'правила'),
    (N'methodology.part.rules', N'kz', N'ережелер'),
    (N'methodology.part.categoryRule', N'ru', N'правило категории'),
    (N'methodology.part.categoryRule', N'kz', N'санат ережесі'),
    (N'methodology.part.categoryList', N'ru', N'перечень категорий'),
    (N'methodology.part.categoryList', N'kz', N'санаттар тізімі'),
    (N'methodology.part.substanceSet', N'ru', N'состав веществ'),
    (N'methodology.part.substanceSet', N'kz', N'заттар құрамы'),
    (N'methodology.part.requiredInputs', N'ru', N'обязательные входные колонки'),
    (N'methodology.part.requiredInputs', N'kz', N'міндетті кіріс бағандары'),
    (N'methodology.part.outputSet', N'ru', N'состав выходов'),
    (N'methodology.part.outputSet', N'kz', N'шығыстар құрамы'),
    (N'methodology.part.outputs', N'ru', N'выходы'),
    (N'methodology.part.outputs', N'kz', N'шығыстар'),
    (N'methodology.part.testSet', N'ru', N'состав тестов'),
    (N'methodology.part.testSet', N'kz', N'тесттер құрамы'),
    (N'methodology.part.tests', N'ru', N'тесты'),
    (N'methodology.part.tests', N'kz', N'тесттер'),
    (N'methodology.child.constant', N'ru', N'Константа'),
    (N'methodology.child.constant', N'kz', N'Тұрақты'),
    (N'methodology.child.rule', N'ru', N'Правило'),
    (N'methodology.child.rule', N'kz', N'Ереже'),
    (N'methodology.child.categoryRule', N'ru', N'Правило категории'),
    (N'methodology.child.categoryRule', N'kz', N'Санат ережесі'),
    (N'methodology.child.category', N'ru', N'Категория'),
    (N'methodology.child.category', N'kz', N'Санат'),
    (N'methodology.child.output', N'ru', N'Выход'),
    (N'methodology.child.output', N'kz', N'Шығыс'),
    (N'methodology.child.test', N'ru', N'Тест'),
    (N'methodology.child.test', N'kz', N'Тест'),
    (N'methodology.child.substance', N'ru', N'Вещество'),
    (N'methodology.child.substance', N'kz', N'Зат'),
    (N'methodology.child.requiredInput', N'ru', N'Обязательная входная колонка'),
    (N'methodology.child.requiredInput', N'kz', N'Міндетті кіріс бағаны')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- I18N:methodology-parts ── кінець секції ──
-- I18N:methodology-parts-en ── en до секції вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'methodology.part.calcModes', N'en', N'calculation modes', 1),
    (N'methodology.part.scriptText', N'en', N'the script text', 1),
    (N'methodology.part.engine', N'en', N'the engine', 1),
    (N'methodology.part.contentHash', N'en', N'the checksum', 1),
    (N'methodology.part.publish', N'en', N'publication', 1),
    (N'methodology.part.formulaSet', N'en', N'the formula set', 1),
    (N'methodology.part.formulas', N'en', N'formulas', 1),
    (N'methodology.part.constantSet', N'en', N'the constant set', 1),
    (N'methodology.part.constants', N'en', N'constants', 1),
    (N'methodology.part.ruleSet', N'en', N'the rule set', 1),
    (N'methodology.part.rules', N'en', N'rules', 1),
    (N'methodology.part.categoryRule', N'en', N'the category rule', 1),
    (N'methodology.part.categoryList', N'en', N'the category list', 1),
    (N'methodology.part.substanceSet', N'en', N'the substance set', 1),
    (N'methodology.part.requiredInputs', N'en', N'required input columns', 1),
    (N'methodology.part.outputSet', N'en', N'the output set', 1),
    (N'methodology.part.outputs', N'en', N'outputs', 1),
    (N'methodology.part.testSet', N'en', N'the test set', 1),
    (N'methodology.part.tests', N'en', N'tests', 1),
    (N'methodology.child.constant', N'en', N'Constant', 1),
    (N'methodology.child.rule', N'en', N'Rule', 1),
    (N'methodology.child.categoryRule', N'en', N'Category rule', 1),
    (N'methodology.child.category', N'en', N'Category', 1),
    (N'methodology.child.output', N'en', N'Output', 1),
    (N'methodology.child.test', N'en', N'Test', 1),
    (N'methodology.child.substance', N'en', N'Substance', 1),
    (N'methodology.child.requiredInput', N'en', N'Required input column', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- I18N:methodology-parts-en ── кінець секції ──
-- I18N:period-state-and-middleware ── ru/kz AC-4: зведення пропущених переходів періоду; конверсія між розмірностями; власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-UOM-4221.differentDimension', N'ru', N'Контекстный коэффициент не может быть пересчётом между разными размерностями.'),
    (N'err.ECR-UOM-4221.differentDimension', N'kz', N'Контекстік коэффициент әртүрлі өлшемдер арасындағы түрлендіру бола алмайды.'),
    (N'periodState.skipped.backward', N'ru', N'Границы изменились после смены политики, состояние остаётся; обратный переход возможен только ручным Reopen.'),
    (N'periodState.skipped.backward', N'kz', N'Саясат өзгергеннен кейін шекаралар өзгерді, күй сақталады; кері көшу тек қолмен Reopen арқылы жасалады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- I18N:period-state-and-middleware ── кінець секції ──
-- I18N:period-state-and-middleware-en ── en до секції вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-UOM-4221.differentDimension', N'en', N'A contextual coefficient cannot be a conversion between different dimensions.', 1),
    (N'periodState.skipped.backward', N'en', N'The boundaries changed after the policy change; the stored state stays. A backward transition is only possible by a manual Reopen.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- I18N:period-state-and-middleware-en ── кінець секції ──
-- I18N:notify-delivery ── ru/kz AC-3: причини відмов доставки сповіщень у журналі доставок (конверт + ключ); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'notify.delivery.duplicateSuppressed', N'ru', N'То же событие уже отправлялось в этот канал в течение {minutes} мин.'),
    (N'notify.delivery.duplicateSuppressed', N'kz', N'Дәл осы оқиға осы арнаға соңғы {minutes} мин ішінде жіберілген.'),
    (N'notify.delivery.noSender', N'ru', N'Для транспорта {kind} не зарегистрирован отправитель.'),
    (N'notify.delivery.noSender', N'kz', N'{kind} транспорты үшін жіберуші тіркелмеген.'),
    (N'notify.delivery.noRecipients', N'ru', N'Адресатов нет: ни у одного активного пользователя не включено получение алертов и почты.'),
    (N'notify.delivery.noRecipients', N'kz', N'Алушылар жоқ: бірде-бір белсенді пайдаланушыда ескертулер мен пошта алу қосылмаған.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- I18N:notify-delivery ── кінець секції ──
-- I18N:notify-delivery-en ── en до секції вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'notify.delivery.duplicateSuppressed', N'en', N'The same event was already sent to this channel within the last {minutes} min.', 1),
    (N'notify.delivery.noSender', N'en', N'No sender is registered for the transport {kind}.', 1),
    (N'notify.delivery.noRecipients', N'en', N'No recipients: no active user has alerts and email enabled.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- I18N:notify-delivery-en ── кінець секції ──
