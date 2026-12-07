<!-- audience: admin -->
# A1. Projects and the reporting campaign

This section describes two screens of the “Work” group that the administrator sees: “Projects” (reporting years) and “Reporting campaign” (a summary across all projects for a period).

The tabs of the project card (“Periods”, “Templates”, “Lifecycle”, “General”) and the approval route are described in section A8.5.

## A1.1. Projects

![The list of projects: status, current period, state of months, closing date](img/admin/projects.webp)

A project is one reporting year: its months, settings and documents. Open a project to manage all of this in one place.

On the screen:

1. The “New project” button (top right).
2. The table: “Project”, “Status”, “Current period”, “State”, “Closes”.
   - “Status” — for example, “Active”.
   - “Current period” — for example, “November 2026”.
   - “State” — which months are open (“Open: Oct, Nov, Dec 2026”).
   - “Closes” — the nearest date when an open month becomes read-only (“Dec 15, 2026”, with “October 2026 closes” under it).
3. Under the table there is an expandable block “What Status and Closes mean”: “Draft” — the project is being set up and there are no reports yet; “Active” — people are reporting; “Archived” — read-only.

The project name (for example, “LANDUI2026”) is a link to the project card.

How the state of months changes by the calendar (the period policy): in the standard setup a month opens at once, a grace period starts after 15 days, and the month closes after 45 days. Period states are recalculated automatically every 10 minutes. Only someone with a special right can reopen a closed period. Whether these terms suit your regulations is decided by the customer.

## A1.2. Reporting campaign

![Reporting campaign: documents by state and the “Holding up the campaign” list](img/admin/admin_campaign.webp)

The screen shows how report submission is going for the selected month across all projects. The count covers all projects of the period, not only those you have access to.

1. At the top right, choose a month with the arrows or by selecting the name (“December 2026”).
2. “Documents by state” — the number of documents: “Draft”, “Submitted”, “Rejected”, “Approved”.
3. “Holding up the campaign” — how many projects are “Overdue”, “At risk”, “In progress”, “Done”.
4. If nobody is holding it up, the system writes: “Nobody is holding up the campaign. No project has missed the submission deadline or come close to it. Projects in progress are counted in the totals”.

The screen is available only to those who were given the special right to view the campaign. The system administrator has it by default.

## A1.3. Documents for the administrator

On the main “Documents” screen the administrator has an extra “Recalculate” button. In all other respects the screen is the same as for a user (section 3).

Project-wide or bulk recalculation is available only to those who have the recalculation right. An executor recalculates only their own document (section 4.10).

## Frequently asked questions

- **Do the standard opening and closing terms suit us?** The customer decides this. The terms are set by the period policy.
- **How do I reopen a closed period?** This needs a special (“dangerous”) right. By default no role has it; the administrator grants it by creating a new role.

Step by step: [A9. How to: projects and campaign](a09-kak-proekty-i-kampaniya.md)
