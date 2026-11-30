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
