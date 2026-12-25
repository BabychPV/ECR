-- PIB:binding-scope ── ru/kz: a binding belongs to the template and acts in all its documents; a row of one document is not bound ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-INT-0422.bindingDocumentRow', N'ru', N'Строка не привязана: её добавили в одном документе, в шаблоне её нет, а привязка действует во всех документах шаблона. Попросите администратора шаблона добавить строку в шаблон или введите числа вручную.'),
    (N'err.ECR-INT-0422.bindingDocumentRow', N'kz', N'Жол байланыстырылмады: ол бір құжатта қосылған, үлгіде жоқ, ал байланыстыру үлгінің барлық құжаттарында әрекет етеді. Үлгі әкімшісінен жолды үлгіге қосуды сұраңыз немесе сандарды қолмен енгізіңіз.'),
    (N'err.ECR-INT-0422.bindingDocumentRow.title', N'ru', N'Строка есть только в одном документе'),
    (N'err.ECR-INT-0422.bindingDocumentRow.title', N'kz', N'Жол тек бір құжатта бар'),
    (N'piBinding.scopeAllDocuments', N'ru', N'Привязка принадлежит шаблону и заполняет эту строку во всех его документах, а не только в открытом. Если числа нужны только в одном документе, отмените и введите их там вручную.'),
    (N'piBinding.scopeAllDocuments', N'kz', N'Байланыстыру үлгіге тиесілі және осы жолды тек ашық құжатта емес, үлгінің барлық құжаттарында толтырады. Сандар бір ғана құжатқа керек болса, бас тартыңыз да, оларды сол құжатта қолмен енгізіңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PIB:binding-scope ── кінець секції ──
-- PIB:binding-scope ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-INT-0422.bindingDocumentRow', N'en', N'The row was not bound: it was added in one document and is not in the template, and a binding acts in all documents of the template. Ask a template administrator to add the row to the template, or enter the numbers by hand.', 1),
    (N'err.ECR-INT-0422.bindingDocumentRow.title', N'en', N'The row is only in one document', 1),
    (N'piBinding.scopeAllDocuments', N'en', N'The binding belongs to the template and fills this row in all its documents, not only in the one that is open. If only one document needs these numbers, cancel and enter them there by hand.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PIB:binding-scope ── кінець секції ──
-- PIB:binding-year ── changed texts: cells of a year layout are bound to PI, only its old mappings are not converted ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'err.ECR-INT-0409.bindingRoutedTable', N'en', N'The table "{table}" routes months to their own periods: binding cells to PI is not supported there yet.', N'The mapping was not converted: the table "{table}" keeps the months of the year in their own periods, and such mappings are not converted. Remove the mapping and bind the cell to PI in the template.'),
    (N'err.ECR-INT-0409.bindingRoutedTable', N'ru', N'Таблица «{table}» распределяет месяцы по своим периодам: привязка ячеек к PI здесь пока не поддерживается.', N'Сопоставление не переведено: таблица «{table}» хранит месяцы года в своих периодах, такие сопоставления не переводятся. Удалите сопоставление и привяжите ячейку к PI в шаблоне.'),
    (N'err.ECR-INT-0409.bindingRoutedTable', N'kz', N'«{table}» кестесі айларды өз кезеңдеріне бөледі: мұнда ұяшықтарды PI-ге байланыстыру әзірге қолдау көрсетілмейді.', N'Сәйкестендіру ауыстырылмады: «{table}» кестесі жылдың айларын өз кезеңдерінде сақтайды, мұндай сәйкестендірулер ауыстырылмайды. Сәйкестендіруді жойып, ұяшықты үлгіде PI-ге байланыстырыңыз.'),
    (N'err.ECR-INT-0409.bindingRoutedTable.title', N'en', N'Binding to PI is not available for this table', N'The mapping of this table is not converted'),
    (N'err.ECR-INT-0409.bindingRoutedTable.title', N'ru', N'Привязка к PI недоступна для этой таблицы', N'Сопоставление этой таблицы не переводится'),
    (N'err.ECR-INT-0409.bindingRoutedTable.title', N'kz', N'Бұл кесте үшін PI-ге байланыстыру қолжетімсіз', N'Бұл кестенің сәйкестендіруі ауыстырылмайды')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- PIB:binding-year ── кінець секції ──
