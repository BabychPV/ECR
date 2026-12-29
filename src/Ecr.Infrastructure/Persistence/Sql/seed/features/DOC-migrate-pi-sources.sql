-- DOC:migrate-pi-sources -- F342: the preview names the cells that lose their PI source: ru/kz (kz to be checked) --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'documents.migrateKindPiSourceRemoved', N'ru', N'Источник PI теряется: в новой версии нет этого столбца'),
    (N'documents.migrateKindPiSourceRemoved', N'kz', N'PI көзі жоғалады: жаңа нұсқада бұл баған жоқ'),
    (N'documents.migrateKindPiSourceTaken', N'ru', N'Источник PI теряется: в новой версии эту ячейку заполняет что-то другое'),
    (N'documents.migrateKindPiSourceTaken', N'kz', N'PI көзі жоғалады: жаңа нұсқада бұл ұяшықты басқа нәрсе толтырады'),
    (N'documents.migrateKindPiSourceNotFitting', N'ru', N'Источник PI теряется: в новой версии у ячейки другая единица, другой тип, период или строка либо её источник PI там убран'),
    (N'documents.migrateKindPiSourceNotFitting', N'kz', N'PI көзі жоғалады: жаңа нұсқада ұяшықтың өлшем бірлігі, түрі, кезеңі немесе жолы басқа, не оның PI көзі онда алынып тасталған'),
    (N'documents.migrateKindPiSourceSharedVersion', N'ru', N'Источник PI теряется: новую версию уже используют другие проекты, и он появился бы и у них. Если это нужно, привяжите ячейку в новой версии шаблона'),
    (N'documents.migrateKindPiSourceSharedVersion', N'kz', N'PI көзі жоғалады: жаңа нұсқаны басқа жобалар да пайдаланады, ол оларда да пайда болар еді. Қажет болса, ұяшықты үлгінің жаңа нұсқасында байланыстырыңыз'),
    (N'documents.migrateWarnPiSourcesLost', N'ru', N'Некоторые ячейки больше не будут получать числа из PI. Они названы в списке ниже. Уже имеющиеся числа остаются.'),
    (N'documents.migrateWarnPiSourcesLost', N'kz', N'Кейбір ұяшықтар бұдан былай PI-ден сан алмайды. Олар төмендегі тізімде аталған. Бар сандар қалады.'),
    (N'integrationAudit.cellBindingCarried', N'ru', N'Ячейка «{column}» строки «{row}» сохранила поле PI «{field}» при переходе проекта на эту версию.'),
    (N'integrationAudit.cellBindingCarried', N'kz', N'Жоба осы нұсқаға көшкенде «{row}» жолының «{column}» ұяшығы «{field}» PI өрісін сақтады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'documents.migrateKindPiSourceRemoved', N'en', N'PI source is lost: the new version has no such column', 1),
    (N'documents.migrateKindPiSourceTaken', N'en', N'PI source is lost: something else fills this cell in the new version', 1),
    (N'documents.migrateKindPiSourceNotFitting', N'en', N'PI source is lost: the unit, type, period or row of the cell is different in the new version, or its PI source was removed there', 1),
    (N'documents.migrateKindPiSourceSharedVersion', N'en', N'PI source is lost: other projects already use the new version and would get it too. Bind the cell in the new version of the template if they should', 1),
    (N'documents.migrateWarnPiSourcesLost', N'en', N'Some cells will no longer get their numbers from PI. The list below names them. Numbers that are there already stay.', 1),
    (N'integrationAudit.cellBindingCarried', N'en', N'Cell "{column}" of row "{row}" kept its PI field "{field}" when the project moved to this version.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
