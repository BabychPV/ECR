-- F158: which formulas and scripts read a value of a registry record, said before the changed value is saved.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'registries.readers.title', N'ru', N'Формулы и скрипты, которые читают изменённые значения: {count}'),
    (N'registries.readers.title', N'kz', N'Өзгертілген мәндерді оқитын формулалар мен скрипттер: {count}'),
    (N'registries.readers.effect', N'ru', N'После сохранения они работают с новым значением. Формула, которая ищет запись по старому названию или ключу, ничего не найдёт (#N/A); та, что сравнивает старый текст с константой, может дать другое число без ошибки. Проверьте их и при необходимости исправьте их текст либо оставьте старое значение.'),
    (N'registries.readers.effect', N'kz', N'Сақталғаннан кейін олар жаңа мәнмен жұмыс істейді. Жазбаны ескі атауы не кілті бойынша іздейтін формула ештеңе таппайды (#N/A); ескі мәтінді тұрақтымен салыстыратыны қатесіз басқа сан беруі мүмкін. Оларды тексеріп, қажет болса мәтінін түзетіңіз немесе ескі мәнді қалдырыңыз.'),
    (N'registries.readers.mayRead', N'ru', N'О {count} из них по тексту нельзя сказать, читают ли они эти значения. Они стоят в конце списка.'),
    (N'registries.readers.mayRead', N'kz', N'Олардың {count} туралы мәтініне қарап бұл мәндерді оқитынын айту мүмкін емес. Олар тізімнің соңында тұр.'),
    (N'registries.readers.namesHidden', N'ru', N'Их названия видят те, кто может менять описание справочника. Попросите такого человека проверить формулы до сохранения.'),
    (N'registries.readers.namesHidden', N'kz', N'Олардың атауларын анықтамалық сипаттамасын өзгерте алатындар көреді. Сақтамас бұрын формулаларды тексеруді сондай адамнан сұраңыз.'),
    (N'registries.readers.failedTitle', N'ru', N'Не удалось проверить, кто читает изменённые значения'),
    (N'registries.readers.failedTitle', N'kz', N'Өзгертілген мәндерді кім оқитынын тексеру мүмкін болмады'),
    (N'registries.readers.failed', N'ru', N'Формулы и скрипты могут читать эти значения и после сохранения дать другой результат. Нажмите «Сохранить» ещё раз, чтобы повторить проверку, или сохраните без неё.'),
    (N'registries.readers.failed', N'kz', N'Формулалар мен скрипттер бұл мәндерді оқып, сақталғаннан кейін басқа нәтиже беруі мүмкін. Тексеруді қайталау үшін «Сақтау» түймесін қайта басыңыз немесе онсыз сақтаңыз.'),
    (N'registries.readers.notLoadedTitle', N'ru', N'Не удалось показать, кто читает изменённые значения'),
    (N'registries.readers.notLoadedTitle', N'kz', N'Өзгертілген мәндерді кім оқитынын көрсету мүмкін болмады'),
    (N'registries.readers.notLoaded', N'ru', N'Часть страницы со списком формул и скриптов не загрузилась. Ничего не сохранено, всё введённое на месте. Проверьте соединение и попробуйте ещё раз.'),
    (N'registries.readers.notLoaded', N'kz', N'Беттің формулалар мен скрипттер тізімі бар бөлігі жүктелмеді. Ештеңе сақталған жоқ, енгізгеніңіз орнында. Байланысты тексеріп, қайталап көріңіз.'),
    (N'registries.readers.keepEditing', N'ru', N'Продолжить правку'),
    (N'registries.readers.keepEditing', N'kz', N'Өңдеуді жалғастыру'),
    (N'registries.readers.saveAnyway', N'ru', N'Всё равно сохранить'),
    (N'registries.readers.saveAnyway', N'kz', N'Бәрібір сақтау')
       ) AS v ([Key], Lang, Val)
 OPTION (RECOMPILE);
GO

INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'registries.readers.title', N'en', N'Formulas and scripts that read what you changed: {count}', 1),
    (N'registries.readers.effect', N'en', N'After the save they work with the new value. A formula that looks a record up by the old name or key finds nothing (#N/A); one that compares the old text with a constant may give another number without an error. Check them and correct their text if needed, or keep the old value.', 1),
    (N'registries.readers.mayRead', N'en', N'Of {count} of them it cannot be told from the text whether they read these values. They are at the end of the list.', 1),
    (N'registries.readers.namesHidden', N'en', N'Their names are shown to people who may change the definition of the registry. Ask one of them to check the formulas before you save.', 1),
    (N'registries.readers.failedTitle', N'en', N'It could not be checked who reads what you changed', 1),
    (N'registries.readers.failed', N'en', N'Formulas and scripts may read these values and give another result after the save. Press Save again to repeat the check, or save without it.', 1),
    (N'registries.readers.notLoadedTitle', N'en', N'It could not be shown who reads what you changed', 1),
    (N'registries.readers.notLoaded', N'en', N'The part of the page with the list of formulas and scripts was not loaded. Nothing is saved, and what you typed is still here. Check the connection and try again.', 1),
    (N'registries.readers.keepEditing', N'en', N'Keep editing', 1),
    (N'registries.readers.saveAnyway', N'en', N'Save anyway', 1)
       ) AS v ([Key], Lang, Val, Scope)
 OPTION (RECOMPILE);
GO
