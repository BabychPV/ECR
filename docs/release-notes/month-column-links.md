# Month columns of a result: links of the template and the setting `Templates:MonthColumnCode`

- Which month columns show an output is decided by the links of the template (`cfg.MonthInputAlias`, `PUT /api/v1/template-versions/{id}/month-input-aliases`): the columns may have any codes.
- The links decide completely. A column with a link is never taken by its code for another output or input, and once a name has a link, its other months need one too. The methodology page names the months without a link. The publication, the calculation, the recalculation after an edit, missing inputs and the script preview use this one rule.
- Moving a document to another template version: a column code that both versions have keeps its values, as before, whatever it is linked to. Only for a column whose code is gone the link decides: the new column linked to the same name and month takes the values. The plan says when a column is taken by its code while its link names another value. Only two columns that claim the same name and month stop the move; the message names both.
- The hints about empty source months follow the links too, and a message about a rejected row names the month of the column whatever its code is.
- Reading a value by month without a month (`row.X`) is now reported as such, with the way to write it: `row.X[month]`.
- For templates without such links the setting `Templates:MonthColumnCode` decides. Default: `{code}_M{month:00}`, that is `CO2_M01` to `CO2_M12`, as before. Nothing has to be set.
- A pattern has `{code}` and `{month}` (or `{month:00}`), each once, with a letter or an underscore between them. The service does not start with another one.
- ⚠ The setting is for new installations. Changing it where templates already use another pattern leaves their month columns without results at the next publication. Report views and datasets, and the suggestions of the script editor for columns without a link, still use `_M01` to `_M12`.
- No migration, no new rights. The setting goes away once the links of existing templates are filled.
