-- ROWACT:table-rule ── ru/kz: R3 row-active-condition F2 — правило таблиці «Rows excluded when» (обов'язковий статус рядка, AC-6; відмови PUT …/row-exclusion, AC-1); власна порція ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'validation.table.rowStatusRequired', N'ru', N'Колонка «{column}» обязательна: строка с данными и пустым статусом не учитывается в расчёте.'),
    (N'validation.table.rowStatusRequired', N'kz', N'«{column}» бағаны міндетті: деректері бар және мәртебесі бос жол есепке алынбайды.'),
    (N'err.ECR-TMPL-0422.rowExclusionColumn', N'ru', N'Колонка статуса «{columnCode}» должна быть вводимой колонкой-справочником этой таблицы.'),
    (N'err.ECR-TMPL-0422.rowExclusionColumn', N'kz', N'«{columnCode}» мәртебе бағаны осы кестенің енгізілетін анықтамалық бағаны болуы керек.'),
    (N'err.ECR-TMPL-0422.rowExclusionNoValues', N'ru', N'Нужно хотя бы одно значение «{columnCode}», при котором строка учитывается.'),
    (N'err.ECR-TMPL-0422.rowExclusionNoValues', N'kz', N'Жол есепке алынатын «{columnCode}» бағанының кемінде бір мәні қажет.'),
    (N'err.ECR-TMPL-0422.rowExclusionValues', N'ru', N'Значения {values} не принадлежат справочнику колонки «{columnCode}» или удалены.'),
    (N'err.ECR-TMPL-0422.rowExclusionValues', N'kz', N'{values} мәндері «{columnCode}» бағанының анықтамалығына жатпайды немесе жойылған.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- ROWACT:table-rule ── кінець секції ──

-- ROWACT:table-rule ── en: R3 F2 — тексти сервера (ValidationMessageTemplates.RowStatusRequired, відмови ECR-TMPL-0422); ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'validation.table.rowStatusRequired', N'en', N'Column "{column}" is required: a row with data and an empty status is not counted in the calculation.', 1),
    (N'err.ECR-TMPL-0422.rowExclusionColumn', N'en', N'Status column "{columnCode}" must be an input lookup column of this table.', 1),
    (N'err.ECR-TMPL-0422.rowExclusionNoValues', N'en', N'At least one value of "{columnCode}" that makes the row counted is required.', 1),
    (N'err.ECR-TMPL-0422.rowExclusionValues', N'en', N'Values {values} do not belong to the lookup of column "{columnCode}" or are deleted.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- ROWACT:table-rule ── кінець секції ──

-- ROWACT:table-rule-ui ── ru/kz: редактор «Rows excluded when» у конструкторі шаблону (AC-1); власна порція ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'rowExclusion.title', N'ru', N'Строки не учитываются, когда'),
    (N'rowExclusion.title', N'kz', N'Жолдар есепке алынбайды, егер'),
    (N'rowExclusion.hint', N'ru', N'Строка учитывается в расчёте, обязательных полях и Issues, только если статус — одно из выбранных значений. Правило хранится в версии шаблона; изменить его можно только в черновике.'),
    (N'rowExclusion.hint', N'kz', N'Жол есептеуде, міндетті өрістерде және Issues-та мәртебесі таңдалған мәндердің бірі болғанда ғана ескеріледі. Ереже шаблон нұсқасында сақталады; оны тек жобада өзгертуге болады.'),
    (N'rowExclusion.noLookupColumns', N'ru', N'В таблице нет колонок-справочников — статус выбрать не из чего.'),
    (N'rowExclusion.noLookupColumns', N'kz', N'Кестеде анықтамалық бағандар жоқ — мәртебені таңдайтын ештеңе жоқ.'),
    (N'rowExclusion.statusColumn', N'ru', N'Колонка статуса'),
    (N'rowExclusion.statusColumn', N'kz', N'Мәртебе бағаны'),
    (N'rowExclusion.countedValues', N'ru', N'Строка учитывается при значениях'),
    (N'rowExclusion.countedValues', N'kz', N'Жол мына мәндерде ескеріледі'),
    (N'rowExclusion.emptyExcluded', N'ru', N'Пустой статус — строка не учитывается'),
    (N'rowExclusion.emptyExcluded', N'kz', N'Бос мәртебе — жол ескерілмейді'),
    (N'rowExclusion.statusRequired', N'ru', N'Статус обязателен в строке с данными (блокирует подачу)'),
    (N'rowExclusion.statusRequired', N'kz', N'Деректері бар жолда мәртебе міндетті (тапсыруды бұғаттайды)'),
    (N'rowExclusion.readOnly', N'ru', N'Опубликованная версия: правило меняется новой версией шаблона.'),
    (N'rowExclusion.readOnly', N'kz', N'Жарияланған нұсқа: ереже шаблонның жаңа нұсқасымен өзгертіледі.'),
    (N'rowExclusion.save', N'ru', N'Сохранить правило'),
    (N'rowExclusion.save', N'kz', N'Ережені сақтау'),
    (N'rowExclusion.remove', N'ru', N'Убрать правило'),
    (N'rowExclusion.remove', N'kz', N'Ережені алып тастау')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- ROWACT:table-rule-ui ── кінець секції ──

-- ROWACT:table-rule-ui ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'rowExclusion.title', N'en', N'Rows excluded when', 1),
    (N'rowExclusion.hint', N'en', N'A row is counted in the calculation, required fields and Issues only when its status is one of the selected values. The rule is kept in the template version and can be changed only in a draft.', 1),
    (N'rowExclusion.noLookupColumns', N'en', N'The table has no lookup columns to take the status from.', 1),
    (N'rowExclusion.statusColumn', N'en', N'Status column', 1),
    (N'rowExclusion.countedValues', N'en', N'Row is counted when the status is', 1),
    (N'rowExclusion.emptyExcluded', N'en', N'Empty status — row is not counted', 1),
    (N'rowExclusion.statusRequired', N'en', N'Status is required in a row with data (blocks submit)', 1),
    (N'rowExclusion.readOnly', N'en', N'Published version: the rule is changed by a new template version.', 1),
    (N'rowExclusion.save', N'en', N'Save rule', 1),
    (N'rowExclusion.remove', N'en', N'Remove rule', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- ROWACT:table-rule-ui ── кінець секції ──

-- ROWACT:row-calc-status ── ru/kz: R3 F2 — інспектор рядка «counted by / not counted by» і статус розрахунку рядка (AC-8/AC-9); власна порція ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'inspector.rowCalc.title', N'ru', N'Расчёт строки'),
    (N'inspector.rowCalc.title', N'kz', N'Жолдың есебі'),
    (N'inspector.rowCalc.status', N'ru', N'Статус расчёта'),
    (N'inspector.rowCalc.status', N'kz', N'Есептеу мәртебесі'),
    (N'inspector.rowCalc.countedBy', N'ru', N'Учтена методологиями'),
    (N'inspector.rowCalc.countedBy', N'kz', N'Әдістемелер ескерді'),
    (N'inspector.rowCalc.notCountedBy', N'ru', N'Не учтена методологиями'),
    (N'inspector.rowCalc.notCountedBy', N'kz', N'Әдістемелер ескермеді'),
    (N'inspector.rowCalc.reasonInactive', N'ru', N'{code} (статус неактивен)'),
    (N'inspector.rowCalc.reasonInactive', N'kz', N'{code} (мәртебе белсенді емес)'),
    (N'inspector.rowCalc.reasonEmpty', N'ru', N'{code} (статус пуст)'),
    (N'inspector.rowCalc.reasonEmpty', N'kz', N'{code} (мәртебе бос)'),
    (N'inspector.rowCalc.Calculated', N'ru', N'Рассчитана'),
    (N'inspector.rowCalc.Calculated', N'kz', N'Есептелді'),
    (N'inspector.rowCalc.NotCalculatedInactive', N'ru', N'Не рассчитана — статус неактивен'),
    (N'inspector.rowCalc.NotCalculatedInactive', N'kz', N'Есептелмеді — мәртебе белсенді емес'),
    (N'inspector.rowCalc.NotCalculatedEmptyStatus', N'ru', N'Не рассчитана — статус пуст'),
    (N'inspector.rowCalc.NotCalculatedEmptyStatus', N'kz', N'Есептелмеді — мәртебе бос'),
    (N'inspector.rowCalc.Partly', N'ru', N'Частично — учтена не всеми методологиями'),
    (N'inspector.rowCalc.Partly', N'kz', N'Ішінара — барлық әдістемелер ескермеді')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- ROWACT:row-calc-status ── кінець секції ──

-- ROWACT:row-calc-status ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'inspector.rowCalc.title', N'en', N'Row calculation', 1),
    (N'inspector.rowCalc.status', N'en', N'Calculation status', 1),
    (N'inspector.rowCalc.countedBy', N'en', N'Counted by', 1),
    (N'inspector.rowCalc.notCountedBy', N'en', N'Not counted by', 1),
    (N'inspector.rowCalc.reasonInactive', N'en', N'{code} (status inactive)', 1),
    (N'inspector.rowCalc.reasonEmpty', N'en', N'{code} (status empty)', 1),
    (N'inspector.rowCalc.Calculated', N'en', N'Calculated', 1),
    (N'inspector.rowCalc.NotCalculatedInactive', N'en', N'Not calculated — inactive', 1),
    (N'inspector.rowCalc.NotCalculatedEmptyStatus', N'en', N'Not calculated — empty status', 1),
    (N'inspector.rowCalc.Partly', N'en', N'Partly — not counted by every methodology', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- ROWACT:row-calc-status ── кінець секції ──