# The check of units and types takes the column of the own table

- When a template is published, a name without a table in a formula or a rule is the column of the table that holds it, as in the calculation. Before, the
  check took the first column of that code in the whole version: it refused a right formula, or let a formula with a wrong unit pass.
- A table without a sheet is looked up in the sheet of the formula, as in the calculation.
- What to do: a draft that was refused for this reason can be published. A draft that passed before can now be refused with "different units": the numbers
  of such a formula were added without conversion, so put CONVERT into it. Published versions stay as they are.
