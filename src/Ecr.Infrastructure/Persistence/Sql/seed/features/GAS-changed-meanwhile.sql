-- GAS:changed-meanwhile -- F418: a gas composition or a table of limits changed by somebody else is not written over --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-REG-4093.gasStreamChanged', N'ru', N'Изменение не записано: поток «{stream}» изменил кто-то другой после того, как вы его открыли. Данные на экране обновлены, введённое вами осталось. Проверьте и повторите.'),
    (N'err.ECR-REG-4093.gasStreamChanged', N'kz', N'Өзгеріс жазылмады: «{stream}» ағынын сіз ашқаннан кейін басқа біреу өзгертті. Экрандағы деректер жаңартылды, енгізгеніңіз қалды. Тексеріп, қайталаңыз.'),
    (N'err.ECR-REG-4093.gasCaseChanged', N'ru', N'Изменение не записано: вариант «{caseName}» изменил кто-то другой после того, как вы его открыли. Данные на экране обновлены, введённое вами осталось. Проверьте и повторите.'),
    (N'err.ECR-REG-4093.gasCaseChanged', N'kz', N'Өзгеріс жазылмады: «{caseName}» нұсқасын сіз ашқаннан кейін басқа біреу өзгертті. Экрандағы деректер жаңартылды, енгізгеніңіз қалды. Тексеріп, қайталаңыз.'),
    (N'err.ECR-REG-4093.gasVersionChanged', N'ru', N'Изменение не записано: состав «{caseName}» с {from} изменил кто-то другой после того, как вы его открыли. Данные на экране обновлены, введённое вами осталось. Проверьте и повторите.'),
    (N'err.ECR-REG-4093.gasVersionChanged', N'kz', N'Өзгеріс жазылмады: «{caseName}» құрамын ({from} бастап) сіз ашқаннан кейін басқа біреу өзгертті. Экрандағы деректер жаңартылды, енгізгеніңіз қалды. Тексеріп, қайталаңыз.'),
    (N'err.ECR-REG-4093.importRowsReplaced', N'ru', N'Ничего не записано: после проверки файла кто-то другой изменил, создал или удалил строки, которые заменил бы импорт (всего {count}): {keys}. Проверьте файл снова: проверка покажет сохранённые сейчас значения.'),
    (N'err.ECR-REG-4093.importRowsReplaced', N'kz', N'Ештеңе жазылмады: файл тексерілгеннен кейін басқа біреу импорт ауыстыратын жолдарды өзгертті, жасады немесе жойды (барлығы {count}): {keys}. Файлды қайта тексеріңіз: тексеру қазір сақталған мәндерді көрсетеді.'),
    (N'err.ECR-REG-0404.gasCompositionCase', N'ru', N'Изменение не записано: варианта «{caseName}» в этом потоке больше нет. Кто-то другой переименовал или удалил его.'),
    (N'err.ECR-REG-0404.gasCompositionCase', N'kz', N'Өзгеріс жазылмады: бұл ағында «{caseName}» нұсқасы енді жоқ. Басқа біреу оның атын өзгертті немесе жойды.'),
    (N'gasComposition.goneMeanwhile', N'ru', N'Пока вы вводили, кто-то другой удалил или переименовал эту запись, поэтому сохранить её нельзя. Введённое остаётся здесь: его можно скопировать.'),
    (N'gasComposition.goneMeanwhile', N'kz', N'Сіз енгізіп жатқанда басқа біреу бұл жазбаны жойды немесе атын өзгертті, сондықтан оны сақтау мүмкін емес. Енгізгеніңіз осында қалады: оны көшіріп алуға болады.'),
    (N'gasComposition.changedMeanwhile', N'ru', N'Пока вы вводили, кто-то другой изменил эти же поля. Сейчас сохранено: {values}. Кнопка «Сохранить» запишет ваши значения.'),
    (N'gasComposition.changedMeanwhile', N'kz', N'Сіз енгізіп жатқанда басқа біреу осы өрістерді өзгертті. Қазір сақталғаны: {values}. «Сақтау» түймесі сіздің мәндеріңізді жазады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-REG-4093.gasStreamChanged', N'en', N'Nothing was changed: someone else changed the stream "{stream}" after you opened it. The data on the screen is refreshed, what you typed is kept. Check it and try again.', 1),
    (N'err.ECR-REG-4093.gasCaseChanged', N'en', N'Nothing was changed: someone else changed the case "{caseName}" after you opened it. The data on the screen is refreshed, what you typed is kept. Check it and try again.', 1),
    (N'err.ECR-REG-4093.gasVersionChanged', N'en', N'Nothing was changed: someone else changed the composition "{caseName}" from {from} after you opened it. The data on the screen is refreshed, what you typed is kept. Check it and try again.', 1),
    (N'err.ECR-REG-4093.importRowsReplaced', N'en', N'Nothing was written: after the file was checked, someone else changed, created or deleted rows the import would replace ({count} in total): {keys}. Check the file again: the check then shows the values stored now.', 1),
    (N'err.ECR-REG-0404.gasCompositionCase', N'en', N'Nothing was changed: the case "{caseName}" is not in this stream any more. Someone else renamed or deleted it.', 1),
    (N'gasComposition.goneMeanwhile', N'en', N'While you were typing, someone else deleted or renamed this record, so it cannot be saved. What you typed stays here so that you can copy it.', 1),
    (N'gasComposition.changedMeanwhile', N'en', N'While you were typing, someone else changed the same fields. Stored now: {values}. "Save" writes your values.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- GAS:changed-meanwhile -- end --
