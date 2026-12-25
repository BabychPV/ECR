# Get the newest values of the source

Whoever fills in or approves a sheet can ask for the newest values of its sources: menu "More", "Get the newest values of the source". The
item says when the last values came.

- The sources of the month on the screen are read again, the values are written into this document and it is recalculated. The sheet stays as
  it is, open or submitted. The history gets a line with the name of the person.
- Until the values are in the sheet and calculated, submitting and approving wait. A line above the table says how far it is, for everybody
  who has the sheet open.
- When a source does not answer, the line names it, the sheet keeps the earlier values, and approving is possible again.
- An approved or closed month does not change. A document without a source says so.

For the administrator: a source is read once per month of data, whoever asks. Four settings:
`Integration:SourceRefresh:ReuseMinutes` (2: a reading this fresh is used again), `Integration:SourceRefresh:MaxReadingMinutes` (30 minutes: a
source read longer counts as not answering), `Integration:SourceRefresh:MaxHoldMinutes` (120: after that nobody waits for a refresh, even when
no worker runs) and `Integration:SourceRefresh:MaxQuestionsAtOnce` (4: so many questions for the windows of rows may be open at a source at the
same time for one document and month; a smaller limit of the source itself holds as well). No migration, no new rights.

Rows that ask the source for a value of their own time window:

- Every such row of the document and the month is read again, also when its window is closed and had a number: the source may have been
  corrected since. A number a person has typed stays and is not asked for, and a row read within `ReuseMinutes` before the press is not read
  again. Other documents and other months are not touched. In an approved sheet the number stays too; a different one is kept as a value that waits for
  the return of the sheet.
- The rows of one tag are one question to the source, however many they are, and points that several windows need are read once (a tag with more
  than 5,000 points is read in parts). Only where the site has a summary query of the PI SQL Client the source folds each window itself: one
  question for each different window. The rows are read and written 500 at a time.
- When the job of the table is reading the windows, the refresh waits for it instead of reading the same rows beside it, up to
  `MaxReadingMinutes`. When two readings still meet and the source has answered them differently, the row is read once more.
- A row whose start and end were cleared holds nothing, and an earlier failure of it is not named any more. The same when the source of the row is
  switched off, or the row was moved to a source that is switched off.
- A number that met a row being edited is read again by the job of the table also when that job is in the middle of its rows, not only by a
  refresh.
- The coverage journal says "the cell has the number of an earlier window" only when no newer number came. Before, it said so also when the
  right number was written some seconds later.
