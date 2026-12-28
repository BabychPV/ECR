<!-- audience: all -->
# 8. The path of a document from creation to approval

This section covers the whole path of one document step by step: who creates it, how the owner hands out work to executors, how executors fill it in, how a sheet is submitted for approval, how it is passed along the chain of approvers, and how it is approved or returned. Each step is shown on the screen and says who does it. Steps that only an administrator performs are marked with the words “Administrator only”.

The screenshots were taken on the test document “LAND-TEST-ALL-METHODOLOGIES”. Its owner is “Land Owner One” and its executor is “Land Worker One”.

## 8.1. Who takes part

| Role in the process | What they do | Where the role comes from |
|---|---|---|
| Administrator | Sets up the project, templates, periods and the approval route, and gives out roles (sections A1, A5) | The administrator role |
| Document owner | Creates the document, hands months out to executors, checks their work, submits the sheet | The person who created the document. Ownership can be transferred (section 8.3) |
| Executor | Fills in the month handed to them and sends it to the owner | Assigned by the owner. No role in the project is needed |
| Approver | Approves a submitted sheet or returns it | A role with the “Approve” level, or a document participant with the level “Fill in, submit and approve” |

One person can have several roles: for example, the owner fills in and submits on their own.

## 8.2. Step 1. Creating the document

Who: the owner (anyone who has the right to create documents in the project). Administrator only: the project must be active, the needed template must be added to it, and the period must be open (section A1).

1. Open “Documents” and select “New document” (top right corner).
2. The “Project” step: choose a site from the list. The hint on the screen says: “Which site is this report for?”. Select “Next”.

![The “New document” wizard, the “Project” step](img/user/new-document-step1.webp)

3. The “Template” step: choose a template. Only the templates of this project are shown, and the project decides the template version. Select “Next”.

![The “Template” step](img/user/new-document-step2.webp)

4. The “Sheets” step: all sheets are on by default. Clear the check mark on the sheets that do not apply to this site. You need at least one sheet. The server checks the rules for the set of sheets: a group of sheets may require all its sheets or exactly one. Select “Next”.

![The “Sheets” step](img/user/new-document-step3.webp)

5. The “Check” step: the project, the template, its version and the number of sheets are listed. Nothing is created until you select “Create document”. The document appears empty, as a draft. You become its owner.

![The “Check” step](img/user/new-document-step4.webp)

On any step you can select “Back” or “Cancel”. If you entered something and cancel, the system asks “Discard what you entered?”.

When the wizard does not let you create a document:

- there is already a document for this template in the project — the system offers to open it, because the months are inside one document;
- the limit of documents per template in the project is used up;
- the project has no open period or the period is closed. You can create the document, but you can enter data only after the period is opened (contact your administrator).

After creation the document opens. You can give the document name in three languages (the “Document name” fields in English, Русский, Қазақша). It is optional and does not replace the document key.

## 8.3. Step 2. Handing work out to executors

Who: the document owner (and anyone who has the right to manage access).

Open the “More” menu on the document screen and choose “Edit access”. A panel opens on the right with the hint “Hand part of the document over to an executor to fill in, then approve it”.

![The “More” menu with the “Edit access” item](img/user/document-more-menu.webp)

At the top of the panel it says “Owner: …” and there is the “Transfer ownership” link. Below are two tabs: “Periods” (who has which month) and “People” (what access each person has).

![The “Edit access” panel, the “Periods” tab](img/user/edit-access-drawer.webp)

### Hand a period over to an executor

1. Select “Assign period…”.
2. The “What” step: choose one or several periods (“Periods to hand over”; in a monthly project a period is a month). You can leave the “Only sheet (optional)” field empty: then the period is handed over on all sheets. Select “Next”.

![The “Assign period” window, the “What” step](img/user/edit-access-handoff-month.webp)

3. The “To whom” step: type at least two characters of the name in the “Find people” field and choose a person from the “Found people” list. You can choose several. The chosen people are shown in the “Chosen executors” list. If you often hand work to the same group, select “Save as set” and name the set. Later you can choose it in the “Saved set of executors” field.
4. The “Note for executors (optional)” field is text that the executor will see in the document.
5. The “Also allow others by role” switch decides what happens to everyone else. Off: others cannot edit these cells until the period is checked or taken back. On: others who have the right to edit by role can edit them too.
6. Check the summary (“Check the hand-over before applying”) and select “Assign”. If the period is already handed over, the summary warns that the set of executors will be replaced. The message “Assigned periods: N” appears.

If a person cannot see the document or the sheet, “(cannot see the document)” is written next to their name: the handover does not work for them. Ask the administrator to give them a role that opens the project, or add them as a document participant (the next subsection).

### Add a document participant

This is a way to give access to a person who has no role in the project at all.

1. On the panel, select “Add participant”.
2. In the “Who” field, type at least two characters and choose the person.
3. Choose the “Access level”: “View”, “Fill in”, “Fill in and submit” or “Fill in, submit and approve”.
4. “Sheet”: “Whole document” or one sheet. “Table”: “All tables of the sheet” or one table.
5. Select “Grant access”.

![The “Add a document participant” window](img/user/edit-access-add-participant.webp)

Rules worth knowing:

- A participant sees only the part of the document you gave them. A ban from a role is still stronger.
- You cannot give a level higher than your own. For example, only someone who has the “Approve” level themselves can give “Fill in, submit and approve”.
- The access works as long as your rights allow you to give it. If your rights are lowered, the participants’ access is switched off at once.

The “People” tab collects all participants with their level and scope.

![The “People” tab](img/user/edit-access-people.webp)

### What you can do with a handed-over month

In a list row, on the right, there is a “…” menu with the actions: “Edit”, “Remove” (“Take … back from the executors?” — the values entered stay in the document), “Repeat for next period”.

![The row actions menu](img/user/edit-access-row-menu.webp)

### Transfer ownership of the document

Select “Transfer ownership”, choose the new owner and select “Transfer”. The new owner manages the document participants and needs the write right in the project. The previous owner is written to the log.

![The “Transfer document ownership” window](img/user/edit-access-transfer-owner.webp)

## 8.4. Step 3. Filling in by the executor

Who: the executor.

1. Sign in. The “My tasks” button shows a number. In the panel, in the group “Assigned to me”, you see the handed-over months with the status “Assigned”, the “Open” button and, if one is set, a due date. If the date has passed, the status is “Overdue” and there is a hint to ask the owner to extend it.

![The executor’s “My tasks” panel](img/user/worker-my-tasks.webp)

2. Open the document. You see only the part that was handed over to you. Above the table there is a blue banner “Periods assigned to you on this document: N” with the “Details” link. It opens the “Messages” panel on the right: it lists the handed-over periods and tables, the “Owner’s note” (if there is one) and the “Send to owner” button for each period.

![The document as the executor sees it](img/user/worker-document.webp)

![The banner and the “Messages” panel with the handed-over months](img/user/worker-assigned-details.webp)

3. Fill in the tables by the rules of section 4: entering, pasting from Excel, checking (“Check”), autosave.
4. When everything is filled in, select “Send to owner”. The system warns you: after this you cannot edit the month until the owner returns it for rework. Confirm.
5. Changed your mind before the owner checked it? Select “Recall”.

After sending, the month status for the owner becomes “Filled, awaiting validation”, and in your “My tasks” the month will be in the group “Sent to the owner”.

## 8.5. Step 4. The owner checks the executor’s work

Who: the owner.

1. In “My tasks”, the owner sees the group “Awaiting my approval”. In the “Edit access” panel at the top it says “Waiting for review: N”.
2. Open the document and check the data.
3. If everything is correct, select “Approve” in the executor’s row (in “My tasks” — “Approve…”). The dialog asks “Approve …?” and reminds you that all executors marked the month as filled in, and that the executors will lose the right to edit. Confirm. The status becomes “Approved”.
4. If corrections are needed, select “Return…”, describe “What needs to be fixed” and confirm with “Return”. The executor sees your text in the document (“… returned by the owner: reason”) and in “My tasks” in the group “Returned for edits”. The status is “Returned”.

Note: this is a check of the executor’s work inside the document, not the final approval of the report. The final approval is step 6.

## 8.6. Step 5. Submitting a sheet for approval

Who: the owner, or an executor with the level “Fill in and submit”.

1. In the document, choose the sheet and month you need (in the strip of months). You can submit a sheet in the state “Draft” or “Returned”.

![Choosing a month: the state of each month is visible](img/user/month-picker.webp)

2. Select “Check” and fix the errors (section 4.9). Select “Recalculate” if there is the banner “These results are out of date” above the results tables (section 4.10). If the sheet reads data from another document, make sure everything there is approved (section 9).
3. Select “Submit”. The system asks “Submit December 2026?” and reminds you: the sheet for this month will be sent for approval, so check that this is the right month. If there are only warnings, there will be a “Submit anyway” button.
![The “Submit” dialog](img/user/submit-dialog.webp)

4. After submission, the sheet gets the state “Submitted” and is closed for edits. The status line shows who submitted it and when. Until the first approver signs, you can recall the submission with the “Recall submission” button (section 5.4).

The detailed conditions for submitting and the reasons for refusal are in section 5.3.

## 8.7. Step 6. Passing approval along

Who: approvers. Administrator only: the approval route.

There are two modes.

**Without a route.** Approval has one stage: one person with the “Approve” level is enough. They select “Approve”, and the sheet is approved.

**With a route of several steps.** The sheet goes through the steps in turn. Each step is approved by its own role. When the current step is approved, an entry “Step approved” appears in the history, and the sheet moves to the next role. When the last step is approved, the sheet gets the state “Approved”. Only the role of the current step can approve. In “My tasks”, the approver sees the sheet in the group “Awaiting my approval” with the mark “Step N of M”, the “Check” button and the submission time (“Submitted by … · date”). If the numbers on the sheet changed after submission, the sheet has the label “Recalculated after submission”: check them before approving.

Route rules: until the first step is signed, the submission can be recalled; the same role cannot approve two steps in a row; there are no more steps than the limit shown by the editor. A document participant with the level “Fill in, submit and approve” can also approve, but only if the role of the current step suits them.

![The “Return for edits”, “More” and “Approve” buttons in the document header](img/user/document.webp)

Administrator only: where to set up the route. Open “Projects”, choose a project and go to the “Templates” tab. Above the table it says “Approval route for all templates: …” and there is the “Edit approval route…” button. For each template, the “Approval” column shows where the route comes from (“From the project”, “From the template”, “Own route”), and there is the “Edit exception” button (a separate route for one template). More in section A8.

![The “Templates” tab of a project: the approval route](img/admin/project-templates.webp)

![The “Approval route” window: steps and roles](img/admin/approval-route-dialog.webp)

## 8.8. Step 7. Approval or return

Who: the approver.

1. Find what was submitted: “My tasks” → “Awaiting my approval”, or in the list of documents choose “State” “Submitted” (section 5.6).
2. Open the document. Check the data. “Discussion”, “History” (“More” → “History”) and “Compare versions” (“More” → “Compare versions”) help: they show what changed since the last submission.

![The “History” window with all submissions and approvals](img/user/document-history.webp)

3. Check that there is no banner “These results are out of date” (approval does not check for out-of-date results by itself).
4. To approve, select “Approve”. The dialog “Approve …?” explains that the approved figures become final and go into the regulated reports. Confirm with the “Approve” button. The message “The sheet has been approved.” appears.

![The “Approve” dialog](img/user/approve-dialog.webp)

5. To return, select “Return for edits”. The dialog has a required field: write what needs to be fixed. The author sees only this text. After you confirm, the sheet gets the state “Returned”.

![The “Return for edits” dialog](img/user/reject-dialog.webp)

6. You can open an already approved sheet for edits again: the “Reopen for edits” button. The reason is required and stays in the log forever.

If the period is closed, it must be reopened (by an administrator) before the return, otherwise the author cannot correct the data and send it again.

If the sheet is a source for other documents, before “Approve” and “Return for edits” the system shows a window about the impact on dependent documents (section 9.4).

## 8.9. All together: a table of steps

| Step | Who | Where | Was → becomes |
|---|---|---|---|
| 1. Create the document | Owner | “Documents” → “New document” | none → draft |
| 2. Hand out | Owner | “More” → “Edit access” | month → “Assigned” |
| 3. Fill in | Executor | Document, “Send to owner” | “Assigned” → “Filled, awaiting validation” |
| 4. Check | Owner | The access panel, “Approve” or “Return…” | → “Approved” or “Returned” |
| 5. Submit | Owner | The “Submit” button | “Draft” → “Submitted” |
| 6. Pass along the route | Approvers, step by step | “Approve” on their own step | step → “Step approved” |
| 7. Approve or return | The last approver | “Approve” / “Return for edits” | “Submitted” → “Approved” or “Returned” |
| 8. Reopen | Approver | “Reopen for edits” | “Approved” → can be edited again |

At any moment you can see the progress in “More” → “History”: it shows every submission, return and approval with the author, the time and the reason.
