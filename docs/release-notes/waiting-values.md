# A value that an approved month holds back is kept in sight

An approved month never changes by itself. A number that a source brings for it is therefore not written. Until now only the journal of the collection said so.

Now such a number is kept in the table `ext.WaitingCellValue`: the cell, the number, the sheet and month that hold it back, since when, and why the last run did not write it. The line goes when the number is written, or when the source has none any more. This holds for collected values, events and row windows. A value held back by the month of another sheet that reads it is kept too.

If the month is returned while the source is being read, the number is written, not lost. A nightly check asks the sources again for numbers that nothing holds back any more, and removes lines whose cell or mapping no longer exists. If other changes to the same row prevented a write at every attempt, the job comes again after five minutes, also for months outside the ordinary window.

**In the document.** Such numbers are a line in Issues, one for all numbers that the same approved months hold back, and it names all these months: the cell, the approved number, the number of the source. The cells have a mark in their corner, the month strip shows how many wait. It is a warning and blocks nothing. The document list counts them too. Who may reopen the month sees two answers:

- **Reopen the month for edits**: the numbers are written by themselves.
- **Leave as approved**: whoever may reopen one of the sheets that hold the numbers back decides for all of them. The line goes, no number and no state changes. The sheet's history says who decided and when. "Left as approved" at the end of the list shows these numbers again; the decision can be taken back there as long as the month is approved. The line returns if the source brings another number for a cell, or if the approved number itself becomes another. A later approval of the same numbers asks nothing again.

Others see the numbers and whom to ask. Limits from a permit are not kept yet.

**After the update.** Two new empty tables (the values, and the months that hold them back) and one new index on `wf.ApprovalState` (migration `WV01WaitingCellValue`), no new right (the one for reopening is asked), no new setting. A number that was held back before the update appears when its source is read for that month again. An ordinary collection reads only its own window, so for older months that is a collection started by hand for the period, or the return of the month.
