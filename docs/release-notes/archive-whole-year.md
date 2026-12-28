# A year goes to the archive, and comes back, as a whole

- `arc.usp_ArchiveYear` and `arc.usp_RestoreYear` refuse a range that would leave a part of the year in the archive and a part outside of it (error 50026). Nothing is changed, and the text names the missing months and the call to run instead. The rest of a year that is already divided may follow or come back.
- The nightly check names such a year on the page "Consistency issues" (rule "Year only partly in the archive") with the call that puts it right.
- The nightly transfer works as before: it always takes whole years. Nothing has to be done after the update. A script of your own that archives single months has to take the whole year.
