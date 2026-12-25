# Refusals call sheets, tables and columns by their names

- A refusal says "Sheet Pumps cannot be submitted", in the language of the person, not "Sheet 1234" or "S1". Submission, approval, return, recall, deletion of a document or a row, change of the key, the header, permits of a row, archiving, saving of cells and adding of rows.
- For scripts nothing is renamed: `sheetDefId`, `tableCode` and `columnCode` are in the answer as before, the lists `sheets` and `months` have the codes too. New beside them: `sheetName`, `tableName`, `columnName`, `sheetNames` and `sheetMonths`.
- Whoever may not see a sheet is not told its name or code: the deletion of a row then says only that a hidden sheet shows its values.
- No migration, no new rights.
- Findings of a check name columns the same way, in the language of whoever reads them, results stored before included. Empty required fields of the header are listed by their labels (`headerFieldNames` beside `headerFieldCodes`); results stored before show the codes until the next check.
- Whoever configures reads "Volume (VOL)", the name with the code: the template builder, permit types and bindings, event maps, row windows, conditional formats and relations between tables. New beside `targetColumn`: `targetColumnName`. A table or a column of another template is named only to somebody who may read templates (`Template.View`); others see the number or the code as before.
