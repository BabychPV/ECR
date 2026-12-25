-- COLL:d1remap ── ru/kz: D-1 RC20, перенос мапінгів збору при переносі версії шаблону; власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-SCHM-0422.migrateMappingsNotMapped', N'ru', N'Активное сопоставление сбора, событий источника или окна строки указывает на колонку или таблицу, которой нет в целевой версии, либо её место в целевой версии уже занято ({mappingsUnmapped}): {mappingList}. После переноса сбор читал бы точки и ничего не писал. Приостановите это сопоставление (или добавьте колонку в целевую версию и клонируйте заново), затем переносите проект. Сопоставления с соответствующей колонкой переносятся автоматически.'),
    (N'err.ECR-SCHM-0422.migrateMappingsNotMapped', N'kz', N'Жинаудың, көз оқиғаларының немесе жол терезесінің белсенді сәйкестендіруі мақсатты нұсқада жоқ бағанға немесе кестеге сілтейді не оның орны мақсатты нұсқада бос емес ({mappingsUnmapped}): {mappingList}. Көшіруден кейін жинау нүктелерді оқып, ештеңе жазбас еді. Бұл сәйкестендіруді тоқтатыңыз (немесе бағанды мақсатты нұсқаға қосып, қайта клондаңыз), содан кейін жобаны көшіріңіз. Сәйкес бағаны бар сәйкестендірулер автоматты түрде көшіріледі.'),
    (N'documents.migrateRefusalMappingsNotMapped', N'ru', N'Активные сопоставления сбора, событий источника или окна строки указывают на колонки или таблицы, которых нет в целевой версии (или чьё место занято); туда ничего не записалось бы. Сначала приостановите эти сопоставления.'),
    (N'documents.migrateRefusalMappingsNotMapped', N'kz', N'Жинаудың, көз оқиғаларының немесе жол терезесінің белсенді сәйкестендірулері мақсатты нұсқада жоқ бағандарға немесе кестелерге сілтейді (не олардың орны бос емес); оларға ештеңе жазылмас еді. Алдымен осы сәйкестендірулерді тоқтатыңыз.'),
    (N'documents.migrateOtherProjectsWarning', N'ru', N'Сопоставления сбора, событий источника и окна строки общие: после этого переноса другие проекты ({projects}; документов: {documents}) на старой версии не будут собирать данные, пока их тоже не перенесут.'),
    (N'documents.migrateOtherProjectsWarning', N'kz', N'Жинау, көз оқиғалары және жол терезесінің сәйкестендірулері ортақ: осы көшіруден кейін ескі нұсқадағы басқа жобалар ({projects}; құжаттар: {documents}) өздері де көшірілгенге дейін деректерді жинамайды.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- COLL:d1remap ── кінець секції ──
-- COLL:d1remap ── D-1 RC20: перенос мапінгів збору разом із версією шаблону; ru/kz — порцією COLL:d1remap нижче ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-SCHM-0422.migrateMappingsNotMapped', N'en', N'An active collection, source-event or row-window mapping points to a column or table that the target version does not have, or its place in the target version is already taken ({mappingsUnmapped}): {mappingList}. After the move, collection would read points and write nothing. Pause that mapping (or add the column to the target version and clone again), then move the project. Mappings with a matching column move automatically.', 1),
    (N'documents.migrateRefusalMappingsNotMapped', N'en', N'Active collection, source-event or row-window mappings point to columns or tables that the target version does not have (or whose place is taken); nothing would be written there. Pause those mappings first.', 1),
    (N'documents.migrateOtherProjectsWarning', N'en', N'Collection, source-event and row-window mappings are shared: after this move, {projects} other project(s) ({documents} document(s)) still on the old version will not collect until they are moved too.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:d1remap ── кінець секції ──
