<!-- audience: all -->
# 4. Working in a document

This section describes the document screen: how to enter numbers, how autosave works, how to check your data and export it to Excel.

![The document screen: header, status line, action buttons, table and sheet tabs at the bottom](img/user/document.webp)

Open a document by selecting its name in the list (section 3) or with the “Open document” button in quick look.

## 4.1. What is on the screen

From top to bottom:

1. The “breadcrumbs” in the top bar: “Documents › P1-V9-0001 › Stationary Equipment” — the document key and the open sheet. The “← Back to documents” link leads to the list.
2. The name and key of the document. On the right — the year label (“YEAR 2026”).
3. The status line. It shows:
   - the state of the open sheet (“Sheet: Partly submitted”) and the year;
   - how many tables with data are filled in (“Tables with data in the whole document: 29 of 50 · fully filled in: 0”);
   - the saving state (“All changes saved”);
   - the result of the last calculation (“Calculated with issues” and the time);
   - who submitted the month and when (“Sent Dec 1, 2026, land-owner · March 2026”);
   - the summary by month (“Submitted: March–November. Approved: February. Draft: January, December”).
4. On the right — the month selector (“Month: March 2026 — Submitted”) and the action buttons. Which buttons you see depends on the sheet state and your rights. In the example: “Return for edits”, “More”, “Approve”. Submitting and approving are described in section 5.
5. The “Document header” block. It is collapsed and shows the main header fields: work area, contractor, region. Select it to expand it and edit.
6. On the right in the same row: the number of issues (“0 on this sheet · 49 in the document”), the “Discussion” button and the clock icon (history).
7. At the bottom of the screen — the sheet tabs, each with a state label (“Partly submitted”, “Draft”). The arrow buttons on the left scroll the tabs.

## 4.2. The table

- To the left of the table there is a narrow column with the numbers of the tables on the sheet. The “>” arrow expands the list of tables. The button to the left of the table name hides and shows it.
- Above the table — the table name and a hint: “Arrow keys — move · Enter or F2 — edit · Ctrl+V — paste from Excel”. Next to it are the links “Cell markers”, “Keyboard shortcuts” and “All periods”, and the buttons “Refresh” and “expand to full screen”.
- The toolbar: “Undo”, “Redo”, the choice of what the color applies to (“Colour: selection”), “Fill”, “Text color”, the “View” menu and the buttons “Add row” and “Delete row”.
- Above the grid — the line of the selected cell. While nothing is selected, it says: “Select a cell to see what is in it”.
- You change the column width with the mouse — drag the edge of the heading. The width is remembered for you for this table. The reset-widths button brings back the template widths.
- Totals stand under the columns. If the rows of a column have different units, each unit has a total of its own, with the unit beside the number. Rows without a unit have a total without a name. Numbers are not converted from one unit to another. The sum of cells that you select works the same way.
- In a table with the months of a year side by side, a row added after the first period of the year was approved is not in the sums yet; the hint on its number says so. To count it, return that period to work and approve it again.
- Columns that must be filled in are marked with an asterisk (for example, “Equipment type *”). The template sets the cell colors (for example, a red fill by value). You cannot change these rules from the document.
- The unit of measure is shown only in the column heading (“Heading, unit”). The system does not convert units: you enter the value in the unit given in the heading.

## 4.3. Entering numbers

- The decimal separator is a comma or a dot. A comma is accepted only if the number has no dot yet.
- These are not accepted: “1.2,3”, “1.”, “.5”, text, Infinity and NaN.
- Scientific notation is accepted (for example, “1e5”).
- The precision is up to 16 digits after the decimal separator.
- A number is shown with the precision of the column. This is only how it looks on the screen: the saved value does not change.

## 4.4. Pasting from Excel

Ctrl+V pastes a block of values from Excel. Extra digits after the decimal separator are rounded to the precision of the column. The system shows the message “Rounded values: N” and explains that nothing is rounded silently.

A value you type by hand with extra digits is not rounded by the server but rejected: “Some cells were not saved”.

A unit may be written in another case (`KG` for `kg`), as long as it cannot be mistaken for another unit. `Mg` (megagram) is never read as `mg` (milligram): such a cell keeps your text, and you choose the unit from the list.

## 4.5. Autosave

Changes are saved by themselves half a second after your last edit. The state is shown next to the table: “Saving…” → “Saved”. If saving fails, the message says that the changes were not saved, with the reason above.

Besides autosave, there is the “Save (N)” button with the number of unsaved edits, and the “Undo” and “Redo” buttons. Ctrl+S saves right away.

When you close the tab, the system tries to send the unsaved edits.

## 4.6. If your edits did not reach the server

Unsaved edits are also kept in the browser while the tab is open. The next time you open the document, a message appears at the top: “Unsaved changes are stored in this browser”. It has two buttons: “Restore changes” and “Dismiss”.

An edit is not restored if someone else changed the same cell in the meantime or the cell became unavailable (for example, the sheet was submitted).

## 4.7. If another person changed the same cell

If, when you save, it turns out that another user has already changed the cell, the message “Someone else changed these cells” appears. It shows the other person’s value, who entered it and when. Choose:

- “Keep mine” — your value replaces the other one;
- “Discard mine” — your edits are dropped and the other value stays.

## 4.8. Cell states

- Calculated cells (a formula or a methodology) cannot be edited by hand: when you try, the system writes “This cell is calculated”.
- If the sheet is submitted, entering data is closed: “The sheet is submitted; editing is closed until it is reopened”.
- A clock icon with a yellow line under the cell means: the value was saved after the editing window closed, and the period rule allows this with a mark. The edit is valid, and the mark is visible in the table and in the log.
- A cell from a registry: choose an entry from the list. The entry must be valid on the last day of the period.

## 4.9. Checking data

1. Select the check button (“Check”). If the bar is full of approval buttons, it is in the “More” menu.
2. The result appears on the right in the side panel on the “Issues” tab: the issues are grouped by table, and each has a text, a cell address and a level — “Error” or “Warning”.
3. Select an issue, and the system goes to the right cell.
4. An error blocks submitting the sheet. A warning does not (you can confirm it when you submit).
5. If there are no issues, the system reports: “The check found no errors”.

The number of issues is also visible in the status line and in the list of documents (the “Errors” column). It is the same number everywhere. When there are only notes that are not counted, the button in the head of the document says “Issues: notes only”. For a number shared by the whole year the latest check counts: after you correct it, check any month that is not submitted, and its issue goes away in the other months too.

## 4.10. Recalculating methodology results

Template formulas recalculate by themselves: after saving, “Recalculating…” appears, then “Recalculated at HH:MM”. The results of methodologies (emission calculations) are recalculated by themselves too: a few seconds after an edit, a paste, an import, or adding or deleting a row. The calculation state in the status line shows it.

You need the button when the banner “These results are out of date” stays: for example, a registry was changed, the document is very large (more than 20,000 rows in a month), or the administrator turned the automatic recalculation off. To recalculate yourself:

1. Open the “More” menu and select “Recalculate”, or press F9. The data you typed is saved automatically.
2. Wait for the message: “Recalculation finished: the numbers are up to date”.

When recalculation is not available: the sheet is approved, the month is closed and the project window has ended, the project is in the archive, or the screen is too narrow. A submitted sheet is recalculated, and the approver sees a mark about it.

You can restart recalculation of one document no more than 6 times a minute, and of all documents together no more than 30 times a minute. If you go over the limit, the system asks you to wait.

If the banner “These results are out of date” appears above the results table, the data changed after the last calculation. If you have just edited something, wait a few seconds: the banner goes away by itself. If it stays, select “Recalculate”. While the banner is there, you cannot submit a sheet that has a methodology attached.

## 4.11. History and comparing versions

- The clock icon next to the sheet tabs opens the change history of the selected cell: who, when, was → becomes, where the value came from (“Typed by a user” or “Imported”), and the mark “Late edit”. Changes for the last 12 months are shown.
- The general log of changes to all cells is a separate screen, “Change log” (only for those who have this right).
- The history of submitting and approving a sheet and the comparison of versions are described in section 5.

## 4.12. Where a value came from (PI data)

If a cell was filled in by automatic data collection from PI, the side panel on the “Info” tab has a block with the source: the PI tag, the aggregation rule, the units, the period window, the number of collected points and the time of the last collection. The “Raw points and chart” button opens a chart and the raw points for this period. The block is seen by those who see the cell itself. Cells that are entered by hand do not have it.

## 4.13. Export to Excel, CSV, JSON

You need the right to export. Open the “More” menu, the “Export” section, and choose the format you need:

- Excel — one file;
- CSV — an archive with a separate file for each table;
- JSON.

The file is prepared in the background. While it is being built, “Preparing…” is shown. When it is ready, a message with a download link appears; the same link stays in “My tasks” (section 6). Formulas are always exported: in Excel as formulas, in CSV and JSON as the text of the expression. The document header fields are exported too.

The file says about the numbers what the page says:

- a number typed over a formula is exported as that number, not as the formula, with a note;
- a number divided between permits has a note;
- in a file of the year, a row added after the period was approved has a note: the sums of that period leave it out;
- a column with results that are out of date says so in its header, if you see the whole document.

In Excel the notes are comments on the cells, in CSV they are in the file `000-notes.csv`, in JSON they are fields next to the rows and columns.

## 4.14. Import from Excel

You need the right to import. Only an .xlsx file is accepted.

1. In the “More” menu, select “Import from Excel…” and choose the file. The item is visible only when the sheet can be changed.
2. The “Review the import” window appears: what will change, what conflicts, which rows are rejected.
3. Select “Apply”. The button works only if the check is clean.

Import does not create new rows and does not change calculated cells. An empty cell in the file clears the value, except in a required column: there the review names every such cell, and the stored value stays. First add a new row in the document itself with the “Add row” button, then export the file again. If there is even one conflict or one rejected cell, the system says that the file cannot be applied as it is: correct the file and upload it again. The “Document header” sheet in the file is ignored during import: the header is edited in the document. A large file is applied in the background, and you can see the progress in “My tasks”.

## 4.15. The “More” menu

The “More” menu collects the actions on the document. Which items are visible depends on your rights and the sheet state.

![The “More” menu: check, import, export, recalculation, history, comparing versions, edit access, deletion](img/user/document-more-menu.webp)

- “Check” — data check (section 4.9).
- “Import from Excel…” — section 4.14.
- “Excel”, “CSV”, “JSON” — export (section 4.13).
- “Recalculate” (F9) — recalculation of methodology results. The hint says: it recalculates this sheet, and the formulas may read data from other sheets of the same document (section 4.10).
- “History” — all submissions, approvals and returns of the document by month (section 8.8).
- “Compare versions” — section 4.17.
- “Edit access” — handing months over to executors and the document participants (section 8.3).
- “Delete document” — deleting the document. The item is visible only to those who have this right.

## 4.16. Discussion

The “Discussion” button in the row under the header opens the “Discussion” side panel on the right for the table you are working in. This is a conversation between people who can see this table. Everyone who sees the table can read it.

![The “Discussion” panel open on the right](img/user/discussion-panel.webp)

- At the bottom there is the “Message · Month Year” field. The text is plain, up to 4000 characters. Ctrl+Enter or the “Send” button sends the message.
- If you type “@” and the beginning of a name, the system suggests people who can see this table. The person you mention gets an entry in “My tasks” (“You were mentioned”) with the “Open discussion” button.
- Each message shows the author, the time and the month. You can edit your own message (“Edit”, with the mark “edited” next to it) for a limited time and delete it (“Delete” and the confirmation “Delete this message?”). A deleted message is shown as “Message deleted”.
- The filter “Only …” / “All periods” switches between the messages of one month and of all months. In a yearly document all messages are shown, each with a month label.
- If you can read the discussion but cannot write, the panel says so: “You can read this discussion but cannot write in it”.
- The “Discussion” button shows unread messages, and if you were mentioned, the label changes to “Discussion — you were mentioned”.
- Close the panel with the cross or Esc.

The discussion is stored in the system together with the document and does not replace submitting and returning a sheet: the reason for a return is written in the “Return for edits” dialog.

## 4.17. Compare versions

“More” → “Compare versions”. A window opens with two lists: “From version” (choose a submission) and “To version” (“Current state” by default). Select “Compare” to see which values changed between two submissions or between a submission and the current state. Versions of the same period are compared. If the sheet has not been submitted yet, the system says so.

![The “Compare versions” window](img/user/document-compare-versions.webp)

## 4.18. The “Inspector” side panel

If you select the number of issues in the row under the header (“0 on this sheet · 49 in the document”), the “Inspector” with tabs opens on the right.

![Inspector: the “Issues” tab](img/user/issues-panel.webp)

- “Issues” — the check result and calculation problems. The switch “This sheet” / “Whole document” changes the scope. Issues are grouped by table and block. Each has the buttons “Go to” (to the cell), “Where exactly”, “Show cells” and “Details”. Below them, under “For your information, not counted”, stand lines that are in no number: for example, the source data changed after the approval, or a calculation reads a registry field that is no longer used.
- “History” — changes of the selected cell: who, when, was → becomes.
- “Info” — information about the selected cell, including the source of the value from PI (section 4.12). While no cell is selected, it says “No cell selected”.

![Inspector: the “Info” tab](img/user/inspector-info-tab.webp)

Close the panel with the cross in its top right corner.

## 4.19. Header, month, status line and hints

- The “Document header” block (collapsed by default) expands when you select it and shows the header fields: work area, contractor, region.

![The document header, expanded](img/user/document-header-expanded.webp)

- The strip of months under the name of the document shows the state of each month; select a month to open it. The selected month decides what you submit or approve.

![Choosing a month](img/user/month-picker.webp)

- The status line below the strip shows the state of the month, who submitted it and when.

![Who submitted the month and when](img/user/submit-info-popover.webp)

- Selecting “Calculated with issues …” shows the calculation state: when it ran, which months are not recalculated (approved, closed, not open yet) and what started the recalculation (“automatic after your edits”, “scheduled”, “after a source document changed”). If it failed, there is a “Retry” button.

Picture follows: The calculation state.

## 4.20. Working with the table: hints and helper windows

- “Keyboard shortcuts” — a window with the list of shortcut keys.

![The “Keyboard shortcuts” window](img/user/shortcuts-dialog.webp)

- “Cell markers” — an explanation of the colors and icons of cells.

![Cell markers](img/user/cell-legend.webp)

- “Table navigator” (the icon to the left of the table name) — a list of the tables on the sheet for quick jumping. The “Show list of tables (N)” button expands it.

![Table navigator](img/user/table-navigator.webp)

- “All sheets” (at the bottom, next to the arrows) — a list of all sheets of the document with their state, if the tabs do not fit.

![The list of all sheets](img/user/all-sheets-list.webp)

- The “View” menu — table display options.

![The “View” menu](img/user/view-menu.webp)

- “All periods” — opens a table with all periods of the year (12 months, 4 quarters or the year itself) side by side.

![All periods](img/user/all-months-view.webp)

- The “Full screen” button expands the table to the full screen. “Refresh” re-reads the table from the server.
- The “Fill” and “Text color” buttons color the selected cells only for your own convenience; this is not document data.

## 4.21. The “Calculation results” page

For documents with methodologies there is a separate page `/documents/<number>/results`, where all calculated values of the document are shown side by side by month. How to use it is described in section 9.6.

## 4.22. A narrow screen

On a screen narrower than 640 pixels, the document opens in read-only mode. You can see the values but cannot change them. The submit and approve actions stay available. To enter data, open the document on a wider screen.

## Frequently asked questions

- **Can I leave a comment?** Yes, there is “Discussion” (section 4.16). It belongs to a table, not to a single cell.
- **The system does not let me enter a number.** Check the separator and the number of digits (section 4.3).
- **The cell is gray and cannot be edited.** It is calculated, closed by your rights, or the sheet is already submitted.
- **How do I undo my last edit?** Use the “Undo” button or Ctrl+Z; “Redo” is Ctrl+Y.
