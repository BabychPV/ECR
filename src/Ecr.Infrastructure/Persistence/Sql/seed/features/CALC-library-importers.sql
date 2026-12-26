-- CALC:library-importers: what the publication of a library edition says about the methodologies that import it.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-REG-0422.libraryReadsRetired', N'ru', N'{library} не опубликована: с этой версией {reader} прочитала бы поле {fieldCode} справочника {registryCode}, выведенное из употребления, и получила бы пустое значение. Верните поле или измените {library}, затем опубликуйте снова.'),
    (N'err.ECR-REG-0422.libraryReadsRetired', N'kz', N'{library} жарияланбады: бұл нұсқамен {reader} {registryCode} анықтамалығының қолданыстан шығарылған {fieldCode} өрісін оқып, бос мән алар еді. Өрісті қайтарыңыз немесе {library} мәтінін өзгертіңіз, содан кейін қайта жариялаңыз.'),
    (N'publish.warning.importerReadsRetired', N'ru', N'{reader}, как и до этой публикации, может читать поле {fieldCode} справочника {registryCode}, выведенное из употребления, и тогда получает пустое значение. Верните поле или опубликуйте версию {reader} без него.'),
    (N'publish.warning.importerReadsRetired', N'kz', N'{reader} бұл жариялауға дейінгідей {registryCode} анықтамалығының қолданыстан шығарылған {fieldCode} өрісін оқуы мүмкін және сонда бос мән алады. Өрісті қайтарыңыз немесе {reader} нұсқасын бұл өріссіз жариялаңыз.'),
    (N'publish.warning.importerStopped', N'ru', N'{reader} нельзя рассчитать с этой версией {library}: {reason}. Её месяцы останутся устаревшими. Опубликуйте подходящую версию {reader} или версию {library}, в которой есть недостающее.'),
    (N'publish.warning.importerStopped', N'kz', N'{reader} {library} кітапханасының бұл нұсқасымен есептелмейді: {reason}. Оның айлары ескірген күйінде қалады. {reader} үшін сәйкес нұсқаны немесе {library} кітапханасының жетіспейтіні қосылған нұсқасын жариялаңыз.'),
    (N'publish.warning.importersMore', N'ru', N'О методологиях, которые импортируют {library}, есть ещё замечания, здесь не показанные: {count}. Исправьте показанные или откройте методологии, которые импортируют {library}, и проверьте их.'),
    (N'publish.warning.importersMore', N'kz', N'{library} кітапханасын импорттайтын әдістемелер туралы мұнда көрсетілмеген ескертпелер де бар: {count}. Көрсетілгендерін түзетіңіз немесе {library} кітапханасын импорттайтын әдістемелерді ашып, тексеріңіз.')
       ) AS v ([Key], Lang, Val)
 OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-REG-0422.libraryReadsRetired', N'en', N'{library} was not published: with this version {reader} would read field {fieldCode} of registry {registryCode}, which is retired, and get an empty value. Bring the field back or change {library}, then publish again.', 1),
    (N'publish.warning.importerReadsRetired', N'en', N'{reader} can read the retired field {fieldCode} of registry {registryCode}, as before this publication, and then gets an empty value. Bring the field back or publish a version of {reader} without it.', 1),
    (N'publish.warning.importerStopped', N'en', N'{reader} cannot be calculated with this version of {library}: {reason}. Its months stay out of date. Publish a version of {reader} that fits, or a version of {library} with what is missing.', 1),
    (N'publish.warning.importersMore', N'en', N'Importers of {library} have {count} more remarks that are not listed here. Correct those that are listed, or open the methodologies that import {library}, and check them.', 1)
       ) AS v ([Key], Lang, Val, Scope)
 OPTION (RECOMPILE);
GO
