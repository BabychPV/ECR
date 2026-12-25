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

- Every such row of the month is read again, also when its window is closed and had a number: the source may have been corrected since. A
  number a person has typed stays and is not asked for. A row read within `ReuseMinutes` before the press is not read again. So a press costs
  the source one question for each row with a window, 500 rows in one step; submitting and approving wait for it as for any other reading.
- When the job of the table is reading the windows, the refresh waits for it instead of reading the same rows beside it, up to
  `MaxReadingMinutes`. When two readings still meet and the source has answered them differently, the row is read once more.
- A row whose start and end were cleared holds nothing, and an earlier failure of it is not named any more.
