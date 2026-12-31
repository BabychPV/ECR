# The mock-ups, criticised

[`mock-dataset-editor.html`](mock-dataset-editor.html), [`mock-script-suggestions.html`](mock-script-suggestions.html). One file each, five ideas on tabs (arrow keys), `#A` to `#E` in the address, `?theme=dark`. Nothing is loaded from outside. Data invented. Checked in Chrome at 1366 × 768: no error, no horizontal scrolling, the main paths by keyboard alone. Not checked: a screen reader, other browsers, ru and kz texts (longer), tablet and phone.

## Dataset editor

| Idea | Good | Bad |
|---|---|---|
| A. Sentence | "One row is a …" is the question that decides everything, and it is asked first | A list of hundreds of tables does not fit into a gap of a sentence; columns as buttons end at about 30 |
| B. Catalogue and columns | Holds hundreds of things, with search; the author sees what the system has without knowing it; closest to the present screen (sources, matrix) | The most on one screen; "one row is" is only a chosen line on the left and easily overlooked |
| C. Steps | Nobody forgets the drafts; good for the first dataset | The tenth change goes through five steps; the result is seen only at the end; the number of rows comes after the columns that cause it |
| D. Map of links | Shows best why rows multiply | Needs width; a registry with 14 links becomes a web; boxes and lines are hard by keyboard and on a tablet; for one table it is empty decoration |
| E. Table first | The result is always there, "makes more rows 12 → 31" stands where the decision is made | A dataset with 120 columns cannot be built in its header; several sources (UNION) have no place; each step needs a preview, so data and the right to them |

**Recommended: B**, with two things from the others: the sentence of A as the heading of the right side ("One row is a component of a variant of a flow"), and the line of E before a deeper level is taken ("makes more rows: 31 → 402"). The existing matrix of several sources stays below it; B only replaces "Add source" and "Joins". The preview must work without the right to data too: the grid is then empty and says why.

To mend when building: the catalogue loses its place after a choice (keep the scroll position); "not answered" must be words, not only colour (it is); the box about repeated numbers must not jump in and out while columns are chosen.

## Suggestions in the script editor

| Idea | Good | Bad |
|---|---|---|
| A. List with a card | Where the hands are; nothing new to learn; the card says what one row is, its time, and why a thing cannot be used; the editor (Monaco) has the list and the card, so little code | One must know that `source` exists; the card is narrow for long names |
| B. Panel beside the script | Shows what exists to somebody who does not know it | Takes 400 of 1366 px from the script; two places to look; the preview wants the same place |
| C. Search window | Finds by meaning over everything, quick by keyboard | Covers the script just when one wants to read it; a second search beside the editor's own |
| D. Form in the line | No syntax to know, wrong combinations are not offered | Works only for new lines; text changed by hand must be read back into the form: a second parser on the page, which will differ from the first |
| E. Ready examples | Best first hour: two working lines with real names | Useless from the second week; every example must be kept true |

**Recommended: A**, plus the examples of E as ordinary entries of the same list ("limit of the permit chosen in the row"), so no new place is needed. Search by name in three languages, not only by code. Things that do not fit stay in the list, last and grey, with the reason; they are not hidden, or the author looks for them in vain.

To mend when building: Tab inserts only while the list is open, so that Tab still leaves the editor after Escape (Monaco: Ctrl+M must stay); the card is read out with the entry; after a mistake in a name the message of the compiler offers the nearest names from the same catalogue.
