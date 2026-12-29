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

How the state of months changes by the calendar (the period policy): in the standard setup a month opens at once, a grace period starts after 15 days, and the month closes after 45 days. Period states are recalculated automatically every 10 minutes. Only someone with a special right can reopen a closed period. Whether these terms suit your regulations is decided by the customer. After the year ends, the project window decides how long the project still accepts edits (see A1.4).

## A1.2. Reporting campaign

![Reporting campaign: documents by state and the list of documents that need attention](img/admin/admin_campaign.webp)

The screen shows how report submission is going for the selected month across all projects. The count covers all projects of the period, not only those you have access to.

1. At the top right, choose a month with the arrows or by selecting the name (“December 2026”).
2. The top band answers “is the campaign on track”: “Behind” (documents past their last day or with 3 days or less left), the next last day to submit, and “Approved” (documents with every sheet approved).
3. The chips filter the list: “Needs attention” (the default), “Overdue”, “At risk”, “Returned for rework”, “On track”, “Approved”, “All”. Next to them are the search, the project filter and “Group by”: project, report type or “Who must act”.
4. The block “Where the N required sheets are” shows sheets by state. Select a state to list the documents that have such sheets.
5. The list shows one row per document: status, why (for example “1 returned for rework · 2 waiting for approval · 5 d”), the next step (data entry or approver, with names) and “Open document”. If you have no access to the project, the button reads “No access”.
6. Documents on track and approved are folded into one line “Not shown: …”; “Show all” lists them. A long list loads in parts with “Load more”.

The last day to submit comes from the template rule in the project: a template with its own monthly settings or open until year end can have a different last day than the project (“own last day”). There is no separate deadline for approval.

The screen is available only to those who were given the special right to view the campaign. The system administrator has it by default.

## A1.3. Documents for the administrator

On the main “Documents” screen the administrator has an extra “Recalculate” button. In all other respects the screen is the same as for a user (section 3).

Project-wide or bulk recalculation is available only to those who have the recalculation right. An executor recalculates only their own document (section 4.10).

## A1.4. The project window

The **project window** is the period from the start of the project year to its end plus a number of days. While the window is open, the project accepts late edits (as the rule of the template allows) and recalculates numbers. When the window ends, the project is closed for changes. Example: for a project of 2026 with an offset of 45 days the window lasts until February 14, 2027.

The number of days is set on three levels, and the value is always taken live, without frozen copies:

1. The system: the default number of days (“System default…” in the project settings; 45 days at first).
2. The project: its own number of days or “As in the system”. A new project is created “As in the system”; a clone and a next-year project keep the setting of the source project.
3. The template in the project: its own rule or “As in the project”. The window of a template is never wider than the window of the project.

After the last day of the window, the same limit applies to everything at once:

- Data entry. The months of the project stay closed: they do not reopen by themselves, and a month cannot be reopened by hand later than the last day of the window.
- Recalculation. The “Recalculate” button and the automatic and nightly recalculation refuse the closed months: “The project window has ended…”. While the window is open, recalculation works even in a month already closed for input (section A8.5).
- For projects with strict PI stream rules: running the calculation of a PI stream month and changing the “year → source project” record (section A8.5).

To go on working, the administrator extends the window (section [A9](a09-kak-proekty-i-kampaniya.md), A9.10): the limit moves for all of the above at once. An archived project cannot be changed at all.

### Archive of the year

When the window of a project has closed and its year is ready, the project goes to the archive. The “Lifecycle” tab shows the panel “Year readiness for archive” and the “Archive project…” button (A8.5). A year is ready when all months are locked, there are no reopened documents, and every submitted sheet is approved. A sheet that was never submitted does not stop the archive; a sheet returned for rework (rejected, or back in draft after it was submitted) stops it until it is submitted again and approved, or a rejected one can be marked “Not submitted…” with a reason (you can undo it with “Expect again”). Sheets you do not see are not named in the panel, only counted in a line of their own.

- The system marks a ready project archived by itself, and at night moves a whole year to the archive storage once every project of that year is archived. Both switches are **on** by default and can be changed in “Archive settings…” (the “Manage projects” permission in general).
- The owner (or, without an owner, the managers) gets a letter when the project cannot be archived yet, with the reasons, and when it is archived. The list of sheets in the letter has those the person sees; the rest are only counted.
- Archived data stays readable everywhere: sheets, the year overview, exports, report views and datasets (they are marked “in archive”). Any change to an archived year is refused.
- A project can be returned to work with “Return from archive…” (see A8.5).

## Frequently asked questions

- **Do the standard opening and closing terms suit us?** The customer decides this. The terms are set by the period policy.
- **How do I reopen a closed period?** This needs a special (“dangerous”) right. By default no role has it; the administrator grants it by creating a new role.
- **How long after the year ends can figures still be corrected?** As long as the project window is open: 45 days after the end of the year by default, or the number set for the project.
- **Is the project for the next year created by itself?** Yes, by default: the system creates a draft before the year ends. The draft takes no data until the administrator activates it (section A8.5, “The next-year project”).

Step by step: [A9. How to: projects and campaign](a09-kak-proekty-i-kampaniya.md)
