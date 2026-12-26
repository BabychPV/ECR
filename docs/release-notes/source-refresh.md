# Get the newest values of the source

Whoever fills in or approves a sheet can ask for the newest values of its sources: menu "More", "Get the newest values of the source". The
item says when the last values came.

- The sources of the month on the screen are read again, the values are written into this document and it is recalculated. The sheet stays as
  it is, open or submitted. The history gets a line with the name of the person.
- Until the values are in the sheet and calculated, submitting and approving wait. A line above the table says how far it is, for everybody
  who has the sheet open.
- When a source does not answer, the line names it, the sheet keeps the earlier values, and approving is possible again.
- An approved or closed month does not change. A document without a source says so.

For the administrator: a source is read once per month of data, whoever asks. Three settings, all in minutes:
`Integration:SourceRefresh:ReuseMinutes` (2: a reading this fresh is used again) and `Integration:SourceRefresh:MaxReadingMinutes` (30: a
source read longer counts as not answering) and `Integration:SourceRefresh:MaxHoldMinutes` (120: after that nobody waits for a refresh, even
when no worker runs). No migration, no new rights.

Rows that ask the source for a value of their own time window:

- When the job of the table is reading the windows, or is to begin, the refresh waits for it instead of reading the same rows beside it, up to
  `MaxReadingMinutes`. The line above the table says what it waits for and names the sources. When two readings still meet and the source has
  answered them differently, the row is read once more.
- A row whose start and end were cleared holds nothing, and an earlier failure of it is not named any more. The same when the source of the row is
  switched off, or the row was moved to a source that is switched off, or the mapping of the column is switched off.
- A number that met a row being edited is read again by the job of the table also when that job is in the middle of its rows, not only by a
  refresh.
- The coverage journal says "the cell has the number of an earlier window" only when no newer number came. Before, it said so also when the
  right number was written some seconds later. It says so also when the source is switched off before the newer number could be written, and in a
  sheet with the months in columns, where the cell lies in another month than the row.
- A row that somebody keeps editing does not hold up the rows after it: they are read in the same pass, and the edited row once more at its end.

- A cell that a person cleared gets the number of its source again with the next refresh, or with the hourly run at the latest; not in an approved
  or closed month. While the source does not answer, the cell stays empty and is asked for again every hour. To keep another number, type it.

Known limits:

- Except for a cleared cell, a value that a row asks for its own time window is read again only when the window changed or was not complete yet.
- A cell cleared before this release stays empty when its source had answered after that. Type a number into it and clear it again, or change the
  window of the row, and the number comes.
