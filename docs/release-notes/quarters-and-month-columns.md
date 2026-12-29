# Projects of quarters and templates with month columns

- A project whose periods are quarters, or periods of its own, can no longer be made with a template that has columns for single months: nobody can say
  which month of such a period a month column takes. This holds for a new project, a template added to a project, a copy, and a move to a version that
  brings the first month columns. The message names the template and says what to take instead.
- Such projects that exist stay open and unchanged. Their next year is made as before, with the same template, and their documents may take the next
  version of it.
- In such a project the second and later quarters of a document open by their address and in the period choice. Before, the page always went back to
  the first one.
- A project of years: the check of a document now asks for the required inputs of all twelve month columns; before, only January was asked. The check may
  list more warnings than before the update.
- A methodology in a project of quarters no longer takes the value of a single month column for an input: quarter 2 took the column of February. The
  input is empty now and the missing value is named. In a project of years it took the value of January as the input of the whole year; it is empty now,
  too. The list of issues says that the methodology asks for one value while the table keeps one for each month, and names the columns: the author of
  the methodology says how the months are taken, for example as their sum. `period.Month` of a script is the month the quarter begins in (4 for quarter 2, before 2).
  Open quarters and years change at their next calculation, approved ones stay.
- Reports: the field "month" of a data set gives the month the quarter begins in (4 for quarter 2, before 2). A report that filters or joins the data set
  by this field in a project of quarters needs the new number; the filters and joins inside a data set do not use it. Projects of months are the same.
- A new permit in quarter 2 is offered from 1 April (before 1 February), and the marks of a row look at the days of the quarter and name it. The mark
  "only figures of the year changed" is no longer put on a number of the quarter itself, and a changed binding of a methodology asks each quarter for its
  own number.
- A draft of a template that a project of quarters uses already can still get a month column, but it is not published any more: the message names the project
  and what to do. A version that is published stays as it is.
- On the page of a document the buttons, the messages and the list of issues name a quarter as a quarter ("Q2 2026"), not as the month with its number
  ("February 2026" for quarter 2). So do the history, the log of a sheet and the note of a cell. The mark "source changed" in the list of documents does the same.
- The list of issues after "Check" says why a sheet cannot be submitted in the language of the reader, and names the period to recalculate as the project
  counts it. Before, a short English sentence without the period was shown until the page read the stored check.
- A quarter is also named as a quarter in the messages of the jobs, the refusal that says a period of the source document is not approved yet (it
  names the quarter the person has to approve, before its first month), the queues of approvals and returned sheets, the readiness for the archive,
  and the dialogs that delete or move documents. These texts say "period" where they said "month". A project of months keeps the names it has.
