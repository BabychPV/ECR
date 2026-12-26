# A template whose formula reads an attribute that does not exist is not published

A formula can read an attribute of a registry entry, also through a reference to another registry. When that attribute does not exist, the version was published all the same, and only the documents showed an error instead of a number.

Now the publication is refused. The answer lists every such formula, not only the first: sheet, table, row or column, the registry and the missing attribute. A person who may not see that registry is told of it without its name. Correct the formula or add the attribute to the registry, and publish again.

Versions that are already published stay as they are and go on counting. A draft is saved as before, whatever its formulas read. A draft that could be published yesterday can be refused today: the attribute its formula reads does not exist.

A formula that replaces the error itself, `IFERROR(REGFIELD(...), 0)`, is refused too: the attribute can never be read, so the formula always gives the replacement. Write the replacement alone and the number stays.

**What it does not judge.** An entry whose registry is not known from the text, a choice between entries of different registries, a computed name of an attribute, and the validation rules of a table.

**After the update.** No migration, no new right, no new setting.
