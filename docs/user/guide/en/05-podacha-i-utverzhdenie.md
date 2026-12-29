<!-- audience: all -->
# 5. Submitting and approving

This section describes how to submit a sheet for approval, and how to approve, return or recall it. The whole path of a document from creation to approval, with executors involved, is collected in section 8.

![Action buttons in the document header: the month selector, “Return for edits”, “More”, “Approve”](img/user/document.webp)

## 5.1. How states work

The state belongs not to the document as a whole but to a “sheet × month” pair. Different sheets of one document can be in different states.

The path of a sheet: “Draft” → “Submitted” → “Approved” (or “Returned”).

Besides the sheet state, each month has a period state. It decides whether you can enter data:

| Period | What it means |
|---|---|
| Not open yet | You cannot enter data yet. |
| Open | Normal work: entering, importing, submitting. |
| Grace period | The submission deadline has passed, but edits are still accepted. The document gets the mark “Late edits”. |
| Closed | View only. To edit, an administrator must reopen the period. |

An archived project opens read-only.

## 5.2. Who can do the actions

The rights to submit, approve and return depend not on one role alone but also on the access level to the project or sheet. The administrator sets this up. So a button may be visible, but the server refuses if you do not have enough rights. In this case the system explains the reason. Contact your administrator.

## 5.3. How to submit a sheet

1. Choose a month and a sheet in the state “Draft” or “Returned”.
2. Check the data (section 4.9). You must fix the errors.
3. Select the “Submit” button.
4. If there are only warnings, the system shows their list and offers to submit anyway. Your confirmation is written to the log. You cannot get around errors this way.
5. After success, a message appears saying that the sheet is submitted. The tables are closed for edits for everyone.

Submitting is blocked if:

- the sheet with an attached methodology has out-of-date results — first select “Recalculate” (section 4.10);
- a row has a registry entry that is no longer valid — choose a valid entry in the row or contact the registry administrator;
- you typed a number in place of a calculated one and the permit changed in that period — select the cell, press “Divide between permits” on the “Info” tab and enter the part of each permit; together they must give the number exactly. A number that the formula calculated itself does not stop the submission;
- there are errors in tables that you cannot see — contact the project owner;
- your access level is not enough — ask the administrator to raise it.

In a document that shows the whole year, a month is stopped by its own columns and rows only: an empty required cell of December does not stop January. A cell without a month, such as the permit of a row, is checked in every month. A yearly total is kept in the first month of the year, so an error in its formula stops that month: correct the number it is calculated from, whichever month that number is in.

## 5.4. How to recall a submission

If you need to cancel a submission, select “Recall submission”. The sheet becomes a draft again. The conditions: you submitted this sheet yourself, you have the same rights as for submitting, and approval has not started yet. You must give a reason.

## 5.5. A sheet was returned

If the sheet was returned (“Returned”), you can see the reason in the history and on the sheet tabs. Correct the data and submit the sheet again. The previous submission stays in the history, and a new submission creates a new version that you can compare with the old one.

In “My tasks” (section 6), all sheets returned to you are collected in one list.

## 5.6. For the approver: how to find what was submitted

1. In the list of documents, select the “Submitted” counter or choose the “State” you need (section 3).
2. On the board, submitted documents are in the “Waiting for approval” column.
3. The eye icon shows the state of the sheets without opening the document.

## 5.7. For the approver: what to check

- The sheet history shows who submitted, returned or rejected it, when, and with what reason.
- “Compare versions” shows what changed between two submissions or between a submission and the current state (“From version”, “To version”, “Compare”). Only versions of the same period are compared.
- “Check” and the “Issues” tab work the same way as for the executor.
- Before approving, check that the banner “These results are out of date” is not shown. The server does not let through a submission with out-of-date numbers, but if the data changed after the submission, approval does not check this by itself. If the banner is there, return the sheet to the executor with the reason “recalculate the results”.
- On a submitted sheet the table frames the cells whose value is not the submitted one any more: new data from a source or a calculation. The hint of the cell says what was submitted. If the submitted number is not known for certain, for example because a methodology binding or a value its rule uses was changed after the submission, the cell has no frame and is counted above the table as not compared. One case is not recognised: a rule that was changed without a record, by publishing a script or importing a template. After such a change return the sheet and have it submitted again.

## 5.8. Approve

1. Select “Approve”.
2. Confirm in the window: the approved numbers become final for the period and go into the regulatory reports. To change them later, the sheet must be returned for rework.
3. A message appears saying that the sheet is approved.

You can both approve and reject a submission that you made yourself: there is no “four eyes” rule. In the log, such an approval is marked as approved by the author of the submission.

If a multi-step approval route is set for the project, the sheet goes through the steps in turn, and only the role of the current step can approve.

## 5.9. Return for edits and reopen

- “Return for edits” — for a submitted sheet. The reason is required: the author will see exactly this text.
- “Reopen for edits” — for a submitted or an already approved sheet. A special right is needed. In a project where work goes “via the owner”, the document owner can also do it, and while the owner is away, the owner’s deputy. The reason is required and stays in the log forever.
- A closed period must first be reopened by an administrator.
- A calculated value that is the same for the whole year (a column without a month) does not change while any month of the year is approved. The Issues list names the column and the approved months under “For your information, not counted”. After you reopen these months, it is calculated again by itself. Totals for the year made by formulas are different: they follow the open months and may change.

## 5.10. Email notifications

The system does not send emails about submitting, approving or returning by itself, unless an administrator turned such rules on. Most often the emails are reminders: a new period is open or the submission deadline has passed. Emails go to the address in your account. If there is no address, there will be no emails. Reminders arrive in the language chosen in the user menu.

## Frequently asked questions

- **The “Submit” button is there, but the system refuses.** You do not have enough access level or the right to submit. Contact your administrator.
- **Why can’t I approve my own sheet?** Only someone who has the matching access level can approve. The owner or reviewer role alone does not give it.
- **The sheet is submitted. How do I make a correction?** It must be recalled or returned for rework. Recall is possible until the approver has signed the first step.
