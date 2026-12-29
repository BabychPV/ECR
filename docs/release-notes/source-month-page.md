# A month of a source is read from its own page

For a source document that has a page for each month, when every page has the columns of all months. The number of October could stand on the page
of January and on the page of October. A document that reads the source got the first one, so it could show another number than the page of October.

- October is read from the page of October. When that page has no number for October, the first other page that has one is taken, as before: no
  number disappears.
- An approved month does not change with this release and gets no mark by itself. It is marked when a number of the source really changes after
  that, on whatever page.
- An open month keeps its number until it is calculated the next time: after a change of the source, or with "Recalculate".
- Approving or reopening a page of a source that is read only when approved reaches every month the page has numbers of, and the dialog names
  these months. Before, only the month of the page.
- "Recalculate the approved ones too" also reaches a month whose number was just cleared on the page of another month.
- Opening a month calculates the documents that read it only for the months its pages have numbers of, not for the whole year. After a move of the
  project to another template version it is the whole year, as before.

Known limits:

- When the page of October has no number and two other pages have different ones, the first one is taken. To decide it, type the number on the page
  of October.
- "Recalculate the approved ones too" knows the months of the last change only. For a month cleared in an earlier change, press it right
  after that change; until then the approved month keeps its mark "the source has changed".

No migration, no new settings, no new rights.
