# A link to a month of a yearly document opens that month

A yearly document is one copy for the whole year. A link to its November used to scroll the table to November, while the month strip, the title and the buttons stood on January, so a decision could be made about the wrong month.

Now the chosen month is in the address (`focusMonth`), and the strip, the title, the decisions and the table read it from there:

- A link from the document list, the approval queue, a letter, the calculation results or a finding opens its month, January included.
- Reload, Back and a copied address keep the month.
- A month with nothing to decide shows no buttons of another month.
- Choosing a month in the strip changes the address and asks the server for nothing. Going to an issue of a month chooses that month.
- A month the person does not have on the sheet is named, and another one is shown.

A document with a copy per month works as before. Opened without a month, a yearly document still offers the oldest month that waits.

**After the update.** No migration, no new right, no setting. Old links work; an old link to January (`periodKey` only) cannot be told from "no month" and opens the oldest month that waits.
