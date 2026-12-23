# Month columns of a result: links of the template and the setting `Templates:MonthColumnCode`

- Which month columns show an output is decided by the links of the template (`cfg.MonthInputAlias`, `PUT /api/v1/template-versions/{id}/month-input-aliases`): the columns may have any codes.
- For templates without such links the setting `Templates:MonthColumnCode` decides. Default: `{code}_M{month:00}`, that is `CO2_M01` to `CO2_M12`, as before. Nothing has to be set.
- A pattern has `{code}` and `{month}` (or `{month:00}`), each once, with a letter or an underscore between them. The service does not start with another one.
- ⚠ The setting is for new installations. Changing it where templates already use another pattern leaves their month columns without results at the next publication. Reports, moving documents and part of the recalculation still use `_M01` to `_M12`.
- No migration, no new rights. The setting goes away once the links of existing templates are filled.
