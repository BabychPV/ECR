-- CALC:library-importers: what the publication of a library edition says about the methodologies that import it.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-REG-0422.libraryReadsRetired', N'ru', N'{library} не опубликована: с этой версией {reader} прочитала бы поле {fieldCode} справочника {registryCode}, выведенное из употребления, и получила бы пустое значение. Верните поле или измените {library}, затем опубликуйте снова.'),
    (N'err.ECR-REG-0422.libraryReadsRetired', N'kz', N'{library} жарияланбады: бұл нұсқамен {reader} {registryCode} анықтамалығының қолданыстан шығарылған {fieldCode} өрісін оқып, бос мән алар еді. Өрісті қайтарыңыз немесе {library} мәтінін өзгертіңіз, содан кейін қайта жариялаңыз.'),
    (N'publish.warning.importerReadsRetired', N'ru', N'{reader}, как и до этой публикации, может читать поле {fieldCode} справочника {registryCode}, выведенное из употребления, и тогда получает пустое значение. Верните поле или опубликуйте версию {reader} без него.'),
    (N'publish.warning.importerReadsRetired', N'kz', N'{reader} бұл жариялауға дейінгідей {registryCode} анықтамалығының қолданыстан шығарылған {fieldCode} өрісін оқуы мүмкін және сонда бос мән алады. Өрісті қайтарыңыз немесе {reader} нұсқасын бұл өріссіз жариялаңыз.'),
    (N'publish.warning.importerStopped', N'ru', N'{reader} нельзя рассчитать: {reason}. Её периоды останутся устаревшими. Опубликуйте версию {reader}, которая подходит к импортируемым библиотекам, или версию библиотеки, в которой есть недостающее.'),
    (N'publish.warning.importerStopped', N'kz', N'{reader} есептелмейді: {reason}. Оның кезеңдері ескірген күйінде қалады. {reader} үшін импортталатын кітапханаларға сәйкес нұсқаны немесе кітапхананың жетіспейтіні қосылған нұсқасын жариялаңыз.'),
    (N'err.ECR-REG-0422.libraryReadsRetiredHidden', N'ru', N'{library} не опубликована: с этой версией методология, которая её импортирует, прочитала бы поле справочника, выведенное из употребления, и получила бы пустое значение. У вас нет доступа к этой методологии или справочнику. Попросите администратора назвать их вам или вернуть поле, затем опубликуйте снова.'),
    (N'err.ECR-REG-0422.libraryReadsRetiredHidden', N'kz', N'{library} жарияланбады: бұл нұсқамен оны импорттайтын әдістеме анықтамалықтың қолданыстан шығарылған өрісін оқып, бос мән алар еді. Сізде бұл әдістемеге немесе анықтамалыққа қолжетімділік жоқ. Әкімшіден оларды атауды немесе өрісті қайтаруды сұраңыз, содан кейін қайта жариялаңыз.'),
    (N'publish.warning.importerStoppedByLibrary', N'ru', N'{reader} нельзя рассчитать из-за библиотеки {faulted}, которую она использует: {reason}. Её периоды останутся устаревшими. Опубликуйте версию {faulted} без этой ошибки.'),
    (N'publish.warning.importerStoppedByLibrary', N'kz', N'{reader} пайдаланатын {faulted} кітапханасына байланысты есептелмейді: {reason}. Оның кезеңдері ескірген күйінде қалады. {faulted} кітапханасының осы қатесіз нұсқасын жариялаңыз.'),
    (N'publish.warning.importersMore', N'ru', N'Замечания о методологиях, которые импортируют {library}, не показанные здесь: {count}. Откройте эти методологии и проверьте их. Если вы не можете открыть их или справочник, который они читают, обратитесь к администратору.'),
    (N'publish.warning.importersMore', N'kz', N'{library} кітапханасын импорттайтын әдістемелер туралы мұнда көрсетілмеген ескертпелер: {count}. Осы әдістемелерді ашып, тексеріңіз. Оларды немесе олар оқитын анықтамалықты аша алмасаңыз, әкімшіге жүгініңіз.')
       ) AS v ([Key], Lang, Val)
 OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-REG-0422.libraryReadsRetired', N'en', N'{library} was not published: with this version {reader} would read field {fieldCode} of registry {registryCode}, which is retired, and get an empty value. Bring the field back or change {library}, then publish again.', 1),
    (N'publish.warning.importerReadsRetired', N'en', N'{reader} can read the retired field {fieldCode} of registry {registryCode}, as before this publication, and then gets an empty value. Bring the field back or publish a version of {reader} without it.', 1),
    (N'publish.warning.importerStopped', N'en', N'{reader} cannot be calculated: {reason}. Its periods stay out of date. Publish a version of {reader} that fits the libraries it imports, or a version of the library with what is missing.', 1),
    (N'err.ECR-REG-0422.libraryReadsRetiredHidden', N'en', N'{library} was not published: with this version a methodology that imports it would read a retired field of a registry and get an empty value. You have no access to that methodology or registry. Ask an administrator to name them to you or to bring the field back, then publish again.', 1),
    (N'publish.warning.importerStoppedByLibrary', N'en', N'{reader} cannot be calculated because of library {faulted}, which it uses: {reason}. Its periods stay out of date. Publish a version of {faulted} without this error.', 1),
    (N'publish.warning.importersMore', N'en', N'Remarks about methodologies that import {library} and are not listed here: {count}. Open these methodologies and check them. If you cannot open them or a registry that they read, ask an administrator.', 1)
       ) AS v ([Key], Lang, Val, Scope)
 OPTION (RECOMPILE);
GO
