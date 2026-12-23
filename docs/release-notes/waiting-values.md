# A value that an approved month holds back is kept in sight

An approved month never changes by itself. A number that a source brings for it is therefore not written. Until now only the journal of the collection said so.

Now such a number is kept in the table `ext.WaitingCellValue`: the cell, the number, the sheet and month that hold it back, since when, and why the last run did not write it. The line goes when the number is written, or when the source has none any more. This holds for collected values, events and row windows. A value held back by the month of another sheet that reads it is kept too.

If the month is returned while the source is being read, the number is written, not lost. A nightly check asks the sources again for numbers that nothing holds back any more, and removes lines whose cell or mapping no longer exists.

Not shown to people in this version: the list in the document's Issues comes separately. Limits from a permit are not kept yet.

**After the update.** A new empty table (migration `WV01WaitingCellValue`), no new right, no new setting. A number that was held back before the update appears after the next run of its source.
