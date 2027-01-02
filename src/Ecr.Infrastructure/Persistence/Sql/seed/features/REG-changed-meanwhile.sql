-- REG:changed-meanwhile: new values after somebody else has changed the entries being edited (F445)
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'registries.changed.text', N'en', N'Somebody else has changed {count} {count|entry|entries} that you are editing. Your changes are kept.', 1),
    (N'registries.changed.load', N'en', N'Load the new values', 1),
    (N'registries.changed.loaded', N'en', N'The new values are loaded and your changes are kept. Saving replaces these values:', 1),
    (N'registries.changed.none', N'en', N'The new values are loaded and your changes are kept. Nobody else changed the same fields.', 1),
    (N'registries.changed.both', N'en', N'{entry}, {field}: now {now}, yours {mine}', 1),
    (N'registries.changed.now', N'en', N'{entry}, {field}: now {now}', 1),
    (N'registries.changed.gone', N'en', N'{entry}: deleted, your change of it is dropped', 1),
    (N'registries.changed.more', N'en', N'and {count} more', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'registries.changed.text', N'ru', N'Кто-то другой изменил записи, которые вы правите: {count}. Ваши изменения сохранены на экране.'),
    (N'registries.changed.load', N'ru', N'Загрузить новые значения'),
    (N'registries.changed.loaded', N'ru', N'Новые значения загружены, ваши изменения остались. При сохранении будут заменены:'),
    (N'registries.changed.none', N'ru', N'Новые значения загружены, ваши изменения остались. Те же поля никто не менял.'),
    (N'registries.changed.both', N'ru', N'{entry}, {field}: сейчас {now}, у вас {mine}'),
    (N'registries.changed.now', N'ru', N'{entry}, {field}: сейчас {now}'),
    (N'registries.changed.gone', N'ru', N'{entry}: удалена, ваше изменение снято'),
    (N'registries.changed.more', N'ru', N'и ещё {count}'),
    (N'registries.changed.text', N'kz', N'Сіз өңдеп жатқан жазбаларды басқа біреу өзгертті: {count}. Өзгерістеріңіз экранда сақталды.'),
    (N'registries.changed.load', N'kz', N'Жаңа мәндерді жүктеу'),
    (N'registries.changed.loaded', N'kz', N'Жаңа мәндер жүктелді, өзгерістеріңіз қалды. Сақтағанда мыналар ауыстырылады:'),
    (N'registries.changed.none', N'kz', N'Жаңа мәндер жүктелді, өзгерістеріңіз қалды. Сол өрістерді ешкім өзгертпеген.'),
    (N'registries.changed.both', N'kz', N'{entry}, {field}: қазір {now}, сізде {mine}'),
    (N'registries.changed.now', N'kz', N'{entry}, {field}: қазір {now}'),
    (N'registries.changed.gone', N'kz', N'{entry}: жойылған, өзгерісіңіз алынды'),
    (N'registries.changed.more', N'kz', N'және тағы {count}')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
