<!-- audience: all -->
# 6. My tasks and my groups

This section describes two screens available to everyone: “My tasks” (what is happening with your documents and background operations) and “My groups” (why you have exactly these rights).

## 6.1. My tasks

![The “My tasks” panel: a list of sheets returned for rework, with the reason and the “Open sheet” link](img/user/my-tasks.webp)

The “My tasks” button is in the top bar. It shows two numbers: the background jobs that are running, and what is waiting for you, including the permits to renew.

The panel opens on the right. The list updates by itself. In the screenshot it has the group “Returned for edits” (the number next to the name shows how many sheets are in the group). Each card contains:

- the document and the sheet (“LAND-TEST-ALL-METHODOLOGIES · Mobile Equipment”);
- the document key and the month;
- who returned the sheet and when;
- “Reason” — the text written by the person who returned it;
- the “Open sheet” link.

The “My tasks” panel collects everything that is waiting for you. It can have these groups (only non-empty ones are shown):

- “Awaiting my approval” — sheets submitted to you for approval. The card has “Step N of M” (if the route has several steps), who submitted and when, and the “Check” button. The label “Recalculated after submission” means that the numbers on the sheet changed after submission: check them before approving;
- “Assigned to me” — months that the owner handed over to you to fill in, with the status “Assigned”, “Filled, awaiting validation”, “Overdue” or “Returned for edits”. The “Open” button;
- “Sent to the owner” — months that you filled in and sent;
- “Awaiting my approval” — months that executors filled in and that wait for your check as the owner (the “Approve…” button);
- “Returned for edits” — sheets returned by an approver (as in the screenshot);
- “You were mentioned” — discussions where you were mentioned with “@” (section 4.16);
- “Project tasks” — what a project waits from you as its manager or notification recipient: activate the next-year project, resubmit or approve sheets so that a closed year can be archived, assign a document source project for the year to a stream (also when last year's source project of a stream has no next-year project, so the new year got no source). A task disappears by itself when it is done;
- “Background jobs” — your exports, imports and recalculations;
- “Permits to renew” — only for those who may change permits: permits used in documents that have ended or end within 30 days and have no replacement. The ended ones are on top. A permit leaves the list when its renewal with the same number is activated or when the document goes on to another permit. A draft of the renewal is not enough, nor is a renewal that itself ends within 30 days.

The work of the executor and the owner is described in section 8.

Besides returned sheets, your background operations are also visible here: export to Excel, import, recalculation, a refresh of permit rows, a read of a source. What you started with a button stays in the list with its result, also when ECR joined it to the same operation that somebody else had started. What ECR starts by itself after you save is here only while it runs, or if it failed. If you lose the right to read the document, only the state of the operation is left. Each has a state, progress and the time it was queued. When an export is ready, a link to the file stays here. If an operation failed, the reason and a reference code are shown. You can copy the code and give it to support. You can start a failed operation again with the “Retry” button.

Close the panel with the × icon in its top right corner.

## 6.2. My groups

![The “My groups and roles” screen: your account, groups, active roles](img/user/my-groups.webp)

This screen shows where your access comes from: directory groups give roles, and roles give rights and projects. You cannot change anything here; the administrator does it.

On the screen:

- your name and the account type (in the screenshot “LOCAL” — a local account);
- a yellow banner if your sign-in ticket has no groups at all. The banner explains that this is a setup question, not a rights question: a local account has no groups, and if there are none with a domain sign-in, the ticket was issued without them;
- “Roles you actually have” — the roles that are active now;
- the line “Assigned to you personally” — the roles given to you personally.

The roles of domain accounts are assigned to Active Directory groups, and membership is taken from your sign-in ticket. So this screen shows which of your groups gave roles and which did not.

If your lists are empty or you do not have the menu items you need, open this screen and show it to your administrator.

## Frequently asked questions

- **A task failed. What should I do?** Select “Retry” (if it is yours). If it still does not work, copy the reference code and give it to support.
- **Where can I download the exported file?** In “My tasks”: the link to the ready file stays there.
- **I do not have the roles I need.** Contact your administrator and show them the “My groups” screen.
