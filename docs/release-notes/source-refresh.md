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

Known limit: a value that a row asks for its own time window is read again only when the window changed or was not complete yet.
