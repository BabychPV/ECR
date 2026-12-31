<!-- audience: all -->
# 3. List of documents

Here you find your documents, see their state by month and create new ones.

![List of documents for 2026: filters, counters, a colored strip of months for each document](img/user/documents.webp)

## 3.1. What is on the screen

The “Documents” page opens first and is available to everyone who has the right to view documents.

The list shows the reports of your projects for the selected year. One document is created per site, and all twelve months are inside it.

1. At the top right there are the “Year” field and the “New document” button (the button is shown only to those who are allowed to create documents).
2. Under the heading there are filters:
   - “Search” — by the name or key of the document;
   - “Project”;
   - “Version” — the template version (in the screenshot the field looks inactive while “Project” is set to “All projects”);
   - “State”;
   - “Owner” — for example, “Everyone’s documents”.
3. Switches:
   - “Has late edits” — documents that were edited after the submission deadline;
   - “Reopened periods”;
   - the counter button “Needs recalculation” — the number of documents that need recalculation.
4. The row of counters: “Draft”, “Partly submitted”, “Submitted”, “Approved”, “With issues” (in the example: 1 document partly submitted and 1 with issues).
5. At the right above the table — the switch between “Table” and “Board”.
6. “Period boxes” — the key to the colored cells, described below.

## 3.2. The table and the period boxes

The table columns:

- “Document” — the name, key and project;
- “Template”;
- “Owner”;
- a row of cells by month (J F M A M J J A S O N D — the first letters of the months);
- “Errors” — the number of check issues, “—” if there are no issues or no check was run;
- “Updated” — who changed the document last and when. If the document was edited after the submission deadline, there is an orange mark “Late edits” next to it;
- “Version” — the template version;
- the eye icon — quick look (section 3.4).

Each period box shows the state of that period: of a month, or of a quarter or the whole year in a project that has those. The explanations are given above the table:

- “Open”;
- “Late (flagged)”;
- “Submitted”;
- “Approved”;
- “Locked”;
- “Reopened for this document”;
- “Not open yet”;
- “Returned”;
- “No approval”;
- “Ringed box = current period” — the box shows the current month.

The document name is a link: select it to open the document.

## 3.3. The board

![Board: documents in columns by state](img/user/documents-board.webp)

1. At the right above the list, switch “Table” to “Board”.
2. Documents are arranged in columns: “Draft”, “Partly submitted”, “Waiting for approval”, “Returned or rejected”, “Approved”. An empty column shows “Nothing here”.
3. A card shows the key, the name, the owner and the mark “Late edits”. The card also has an eye for quick look.
4. At the bottom it says how many documents are shown (“Showing all: 1”).

## 3.4. Quick look

![The quick look side panel: name, state, people responsible, the buttons “Close” and “Open document”](img/user/quick-look.webp)

The eye icon opens a side panel without leaving the list. It contains:

- the name and key of the document with a state label (for example, “Partly submitted”);
- the period the data is shown for (“For November 2026”);
- the “Responsible” block: “Owner”, “Last changed by”, “Updated”.

The buttons at the bottom: “Close” and “Open document”. Esc also closes the panel.

## 3.5. How to create a document

Only someone who is allowed to create documents sees the “New document” button. A wizard of four steps starts.

1. The “Project” step. Choose a project. The system fills in the template version itself. You may leave the document name in three languages empty: it is shown next to the key and does not replace it.
2. The “Period” step. Periods that are not open yet are not shown in the list. You can choose a closed period, but the system warns you: the document will be created, but the data can be changed only after the period is reopened.
3. The “Sheets” step. By default all sheets are selected. Clear the check mark on the ones you do not need. The server checks the rules for the set of sheets (a group may require all its sheets or exactly one).
4. The “Check” step. Check the summary and confirm the creation. Nothing is created until you confirm. The new document appears as an empty draft.

The system assigns the number (key) of the document.

You can close the wizard without creating anything with the cancel button or the Esc key.

The “New document” wizard, with pictures of each step, is described in section 8.2, and what happens to the document next is described in section 8.

## 3.6. Who works in your documents while you are away

In a project where owners see only their own documents, you can choose one person who works in your documents on certain days. The documents stay yours, and you can keep working in them too.

1. Press your name at the top right and choose “Stand-in…”. The line is there only if you own documents in such a project.
2. Press “Set a stand-in…”. If you own documents in several projects, choose the project: each project has its own stand-in.
3. Type at least two characters of the name and choose the person.
4. Choose the first and the last day. The last day is included.
5. Leave “All documents” or choose only some.
6. Tick “May also approve” only if the person should approve in your place.
7. Read the summary and press “Set stand-in”.

The person can fill in sheets, submit them and take them back with a reason. Without the tick they can't approve and can't return an approved sheet for editing: you or a person who may approve in the project does it. They never hand your documents on, create or delete them.

Access starts and ends by itself, by the days in the time zone of the project. To end it earlier, press “End now” above the list of documents. Everything the person entered stays, and the history shows their name and yours.

If you work in place of somebody, open “My tasks”: the first section says for whom, until when and what you may do. A document you open in their place says the same at the top.

## Frequently asked questions

- **The list is empty.** A role without access to a project shows nothing. Open “My groups” and check your roles. If your roles are enough, check the filters: clear them.
- **What does “Partly submitted” mean?** The state belongs not to the whole document but to each sheet in each month. “Partly submitted” means that some sheets are submitted and some are not yet.
- **Who can change the document key?** This is a separate dangerous right, and by default nobody has it. A change is possible only with a mandatory reason and only if the document has no submitted or approved sheets.
