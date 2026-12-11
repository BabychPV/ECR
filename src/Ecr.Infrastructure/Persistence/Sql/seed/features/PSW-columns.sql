-- PSW:columns ── integ-pi-source-wizard lane 2: спосіб читання й обрані колонки з ролями (PUT sources/{id}/columns) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-REQ-0422.sourceColumnsMethod', N'en', N'This read method does not fit the entity: a view is read as a view, an event or element template as a template.', 1),
    (N'err.ECR-REQ-0422.sourceColumnsSql', N'en', N'A query is needed only for the "own query" method and must not be empty or too long.', 1),
    (N'err.ECR-REQ-0422.sourceColumnsCount', N'en', N'Select from 1 to {max} columns.', 1),
    (N'err.ECR-REQ-0422.sourceColumnsColumn', N'en', N'Column "{column}": the name and the ECR name must not be empty or too long; the name must not contain ] [ ; or quotes.', 1),
    (N'err.ECR-REQ-0422.sourceColumnsSelectOnly', N'en', N'The entity query must be a single SELECT: other statements are not run.', 1),
    (N'err.ECR-REQ-0422.sourceColumnsDuplicate', N'en', N'Column "{column}" or its ECR name is used twice.', 1),
    (N'err.ECR-REQ-0422.sourceColumnsChangedAtType', N'en', N'Column "{column}" is not a date/time and cannot be the change time.', 1),
    (N'err.ECR-REQ-0422.sourceColumnsKey', N'en', N'Choose exactly one key column.', 1),
    (N'err.ECR-REQ-0422.sourceColumnsSingleRole', N'en', N'Start, end and change time may each be set on one column only.', 1),
    (N'err.ECR-REQ-0422.sourceColumnsStart', N'en', N'Events need a start column: the month of an event is taken from it.', 1),
    (N'integrationAudit.sourceColumnsChanged', N'en', N'Columns of collection entity "{entity}" changed: {count} selected, read as {method}.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-REQ-0422.sourceColumnsMethod', N'ru', N'Этот способ чтения не подходит сущности: вью читается как вью, шаблон событий или элементов — как шаблон.'),
    (N'err.ECR-REQ-0422.sourceColumnsMethod', N'kz', N'Бұл оқу тәсілі нысанға сәйкес келмейді: көрініс көрініс ретінде, оқиғалар немесе элементтер үлгісі үлгі ретінде оқылады.'),
    (N'err.ECR-REQ-0422.sourceColumnsSql', N'ru', N'Запрос нужен только для способа «свой запрос» и не может быть пустым или слишком длинным.'),
    (N'err.ECR-REQ-0422.sourceColumnsSql', N'kz', N'Сұрау тек «өз сұрауы» тәсіліне қажет және бос немесе тым ұзын бола алмайды.'),
    (N'err.ECR-REQ-0422.sourceColumnsCount', N'ru', N'Выберите от 1 до {max} колонок.'),
    (N'err.ECR-REQ-0422.sourceColumnsCount', N'kz', N'1-ден {max} бағанға дейін таңдаңыз.'),
    (N'err.ECR-REQ-0422.sourceColumnsColumn', N'ru', N'Колонка «{column}»: имя и название в ECR не могут быть пустыми или слишком длинными; в имени нельзя ] [ ; и кавычки.'),
    (N'err.ECR-REQ-0422.sourceColumnsSelectOnly', N'ru', N'Запрос сущности должен быть одним SELECT: другие операторы не выполняются.'),
    (N'err.ECR-REQ-0422.sourceColumnsColumn', N'kz', N'«{column}» бағаны: атауы мен ECR-дегі атауы бос немесе тым ұзын бола алмайды; атауында ] [ ; және тырнақшалар болмауы керек.'),
    (N'err.ECR-REQ-0422.sourceColumnsSelectOnly', N'kz', N'Нысан сұрауы бір SELECT болуы керек: басқа операторлар орындалмайды.'),
    (N'err.ECR-REQ-0422.sourceColumnsDuplicate', N'ru', N'Колонка «{column}» или её название в ECR повторяется.'),
    (N'err.ECR-REQ-0422.sourceColumnsDuplicate', N'kz', N'«{column}» бағаны немесе оның ECR-дегі атауы қайталанады.'),
    (N'err.ECR-REQ-0422.sourceColumnsChangedAtType', N'ru', N'Колонка «{column}» — не дата/время и не может быть временем изменения.'),
    (N'err.ECR-REQ-0422.sourceColumnsChangedAtType', N'kz', N'«{column}» бағаны күн/уақыт емес, өзгеру уақыты бола алмайды.'),
    (N'err.ECR-REQ-0422.sourceColumnsKey', N'ru', N'Выберите ровно одну ключевую колонку.'),
    (N'err.ECR-REQ-0422.sourceColumnsKey', N'kz', N'Дәл бір кілт бағанын таңдаңыз.'),
    (N'err.ECR-REQ-0422.sourceColumnsSingleRole', N'ru', N'Начало, конец и время изменения — не более чем по одной колонке.'),
    (N'err.ECR-REQ-0422.sourceColumnsSingleRole', N'kz', N'Басталуы, аяқталуы және өзгеру уақыты — әрқайсысы бір бағаннан аспайды.'),
    (N'err.ECR-REQ-0422.sourceColumnsStart', N'ru', N'Событиям нужна колонка начала: по ней определяется месяц.'),
    (N'err.ECR-REQ-0422.sourceColumnsStart', N'kz', N'Оқиғаларға басталу бағаны қажет: ай сол бойынша анықталады.'),
    (N'integrationAudit.sourceColumnsChanged', N'ru', N'Колонки сущности сбора «{entity}» изменены: выбрано {count}, чтение — {method}.'),
    (N'integrationAudit.sourceColumnsChanged', N'kz', N'«{entity}» жинау нысанының бағандары өзгертілді: {count} таңдалды, оқу — {method}.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PSW:columns ── кінець секції ──
