# Projects of quarters and templates with month columns

- A project whose periods are quarters, or periods of its own, can no longer be made with a template that has columns for single months: nobody can say
  which month of such a period a month column takes. This holds for a new project, a template added to a project, a copy, the project of the next year,
  and a move to a version that brings the first month columns. The message names the template and says what to take instead.
- Such projects that exist stay open and unchanged. Their next year has to be made as a project of months, or with another template; the nightly job
  that prepares next-year projects says so in its record.
- In such a project the second and later quarters of a document open by their address and in the period choice. Before, the page always went back to
  the first one.
- A project of years: the check of a document now asks for the required inputs of all twelve month columns; before, only January was asked. The check may
  list more warnings than before the update.

Known limits:

- A draft version of a template that is already in a project of quarters can still get a month column.
