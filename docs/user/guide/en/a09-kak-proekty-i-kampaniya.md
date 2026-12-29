<!-- audience: admin -->
# A9. How to: projects and campaign

Step-by-step recipes for the administrator on the screens of the “Work” group: projects, their periods, templates in a project, the lifecycle and the reporting campaign. What each screen shows is described in section [A1](a01-proekty-i-kampaniya.md) and in section A8.5 (the project card).

## A9.1. How to create a project

Goal: create a reporting year with its calendar, template version and period policy.

**Who can:** the “Period administrator” or “System administrator” role.

1. In the menu, open the “Work” group and the “Projects” item.
2. Click “New project” at the top right.
3. In the dialog, fill in the fields marked with an asterisk (*):
   - “Code” — the business key; Latin letters, digits and underscores.
   - “Name · English” (required in at least one language; “Name · Русский” and “Name · Қазақша” are optional).
   - “Reporting period” — defines the whole calendar. It cannot be changed once periods exist.
   - “Site time zone (IANA)” — for example `Asia/Atyrau`. Lock dates are calculated in this zone.
   - “Template version” — choose from the published versions. A draft has no frozen structure, so drafts are not offered.
   - “Period policy” — the rule for opening and closing months (see A9.5). The project window of a new project follows the system default; how to change it, see A9.10.
4. Click “Save”.

![The “New project” dialog with the fields “Code”, “Name”, “Reporting period”, “Site time zone (IANA)”, “Template version” and “Period policy”](img/admin-howto/a09-project-new-dialog.webp)

**Result:** the project appears in the list with the status “Draft”. To start the reporting year, open the project and activate it on the “Lifecycle” tab (see A9.6).

**If it does not work:**
- A field marked with an asterisk is empty. “Save” does not work without it.
- The code is already in use. A project code must be unique.
- The template version you need is not in the list. Publish the version first (section [A10](a10-kak-shablony.md)).

## A9.2. How to open a project card

Goal: go to the settings of a specific project.

**Who can:** a role with the “Configure reporting periods” permission (Period.Configure), for example “Period administrator”. Most settings below also need the “Manage projects” permission (Project.Manage) and Manage-level access to the project.

1. Open “Projects”.
2. Click the project name (for example, “LANDUI2026”).
3. In the card, choose a tab at the top: “Periods”, “Templates”, “Lifecycle” or “General”. To return to the list, click “← All projects”.

![The project card with the tabs “Periods”, “Templates”, “Lifecycle” and “General”](img/admin-howto/a09-project-periods.webp)

**Result:** the project card opens on the chosen tab. “Periods” shows the state of each month, “Templates” the attached templates, “Lifecycle” activation, cloning and archiving, and “General” the current period and time zone.

**If it does not work:**
- The tabs are missing. Your role has no permission to configure periods. Ask the system administrator.
- The project opens but is not in the list. The list hides archived projects by default.

## A9.3. How to reopen a closed period

Goal: allow data entry again for a month that is already locked.

**Who can:** only a person who has the special (“dangerous”) permission to reopen a period. No role has it by default; it is granted through a new role (section [A13](a13-kak-bezopasnost.md)).

1. Open the project card and the “Periods” tab.
2. Find the month in the “Locked” state.
3. Click “Reopen” in that month’s row.
4. In the dialog, enter the “Reason”. The field is required: the reason is saved in the audit trail.
5. If needed, fill in “Open until”. If you leave it empty, the period is open until the end of the site day and closes itself at midnight.
6. Click “Reopen period”.

![The “Reopen” dialog for a closed month with the “Reason” and “Open until” fields](img/admin-howto/a09-reopen-dialog.webp)

**Result:** the month gets the state “Open” (or “Late”, if the deadline has passed). Edits are accepted, and an entry with the reason appears in the change log.

**If it does not work:**
- There is no “Reopen” button. Your role has no special permission.
- The dialog does not close. Fill in “Reason”: without it confirmation is not available.
- The documents of the month are still read-only. Check whether the sheet has been submitted or approved (section [5](05-podacha-i-utverzhdenie.md)).
- “Open until” is later than the end of the project window. A month cannot be reopened beyond the window; extend the window first (A9.10).

## A9.4. How to pin the current period

Goal: make the chosen month the current one for everyone in the project, even if the calendar would choose an earlier open month.

**Who can:** a role with the “Configure reporting periods” permission (Period.Configure) and Manage-level access to the project.

1. Open the project card and the “General” tab.
2. In the “Current period” block, click “Pin current period…”.
3. In the dialog, choose “Period to pin” and enter a “Reason”. Both fields are required.
4. Click “Make current”.

![The “General” tab of the project card with the “Current period” block and the “Pin current period…” button](img/admin-howto/a09-project-general.webp)

**Result:** the current period of the project is the chosen month, and the calendar stops choosing the current month by itself. Pinning does not open or close months.

**If it does not work:**
- The current period is still the old one after pinning. Check that the dialog closed without an error, then refresh the page.
- The automatic mode stays on. To return to automatic mode, close the earlier open months on the “Periods” tab.

## A9.5. How to set up a period policy

Goal: set how many days after the start of a month it opens, moves into the grace period and closes.

**Who can:** a role with the “Manage projects” permission (Project.Manage). Policies are shared by all projects that use them, so you also need Manage-level access to every such project; otherwise the system refuses with “The policy is used by projects you do not manage”.

1. Open the project card and the “General” tab.
2. Click “Manage period policies…”.
3. In the table, for the policy you need (for example `ECR-Standard` or `LAND_OPEN`), change “Open offset (days)”, “Grace offset (days)” and “Hard-close offset (days)”. How long after the year ends the project accepts late edits is set separately, in the “Project window” section of the project settings.
4. Click “Save” in that policy’s row.
5. Below the table, check the dates for each month of the project, which are recalculated from the values you entered.

![The “Manage policies” dialog with the offset columns, the “Used by” column and the date preview](img/admin-howto/a09-period-policies.webp)

**Result:** the new timings apply to all projects that use this policy as their project policy. The states of their months change at once, right on saving (and are then kept up to date every 10 minutes). Months that are already closed are not reopened by a policy change.

**If it does not work:**
- A change affected another project. Look at the “Used by” column before saving: the policy may be shared.
- The dates in the preview do not match your regulation. The values are set by the customer; check them against the regulation before saving.

## A9.6. How to clone a project for the next year

Goal: create a new draft project for the next year with the same templates and settings. For a draft that also carries the approval route and access, use the next-year project (A9.12).

**Who can:** a role with the “Manage projects” permission (Project.Manage).

1. Open the project card and the “Lifecycle” tab.
2. Click “Clone project…”.
3. In the dialog, enter the “Code” of the new project and click “Clone project”.

![The “Clone project” dialog with the “Code” field and a note that data is not copied](img/admin-howto/a09-clone-dialog.webp)

**Result:** a new draft project is created, with dates shifted by one year. Copied: the templates in the same versions with their rules, the period policy, the time zone, the kind of period and the window setting (own or “As in the system”). You become the owner, and document access starts in owner mode. Not copied: the approval route (set it as in A9.7), access rights, registries, documents and entered values.

**If it does not work:**
- The “Clone project…” button is unavailable. Check the “Manage projects” permission.
- The code is already in use. Choose another code.
- The clone is not active. Activate it on the same “Lifecycle” tab (“Activate project…”) when you are ready to start the reporting year.

## A9.7. How to set the project approval route

Goal: set who approves submitted sheets of all templates of the project, and in what order.

**Who can:** a role with the “Manage projects” permission (Project.Manage) and Manage-level access to the project. The route can be overridden for a single template (“Edit exception” in the same table).

1. Open the project card and the “Templates” tab.
2. Click “Edit approval route…”.
3. In the dialog, click “Add a step” and choose the role that approves at this step. The same role may appear twice, but not twice in a row.
4. To remove a step, click “Remove” next to it.
5. Click “Save”.

![The “Approval route” dialog with the list of steps, the “Add a step” button and the note about single-stage approval](img/admin-howto/a09-route-dialog.webp)

**Result:** submitted sheets follow the new route. If all steps are removed, the project returns to single-stage approval: one holder of the Approve level is enough.

**If it does not work:**
- A role is not offered. The list shows only roles that can approve. Check the role permissions in section [A13](a13-kak-bezopasnost.md).
- The route will not save. Check that there are no two identical roles in a row.
- The change is not visible in already submitted sheets. The route applies to sheets submitted after saving.

## A9.8. How to recalculate a project

Goal: recalculate all documents of the project after a change to a methodology or a registry.

**Who can:** a role with the recalculation permission (for example, “System administrator”).

1. Open the project card and the “Periods” tab.
2. Click “Recalculate project…”.
3. Read the summary in the dialog: the open months, the number of documents, and the fact that approved sheets and locked months are skipped.
4. Click “Recalculate”.

![The “Recalculate the whole project” dialog with the list of open months and the number of documents](img/admin-howto/a09-recalc-dialog.webp)

**Result:** the recalculation runs in the background. Progress and the result are visible in “Jobs” (section [A14](a14-kak-ekspluatatsiya.md)). Figures in open documents may change when it finishes.

**If it does not work:**
- There is no “Recalculate” button. Your role has no recalculation permission.
- The job failed. Open “Jobs”, find the job and restart it.

## A9.9. How to view the reporting campaign

Goal: see how report submission is going for a month across all projects.

**Who can:** a role with the special permission to view the campaign. By default the system administrator has it.

1. In the menu, open the “Work” group and the “Reporting campaign” item.
2. Choose a month with “Previous period”, “Choose a period” or “Next period”.
3. Read the top band: “Behind”, the next last day and “Approved”.
4. Leave the “Needs attention” chip on, or select another chip or a sheet state in the block “Where the N required sheets are”.
5. To see whom to chase, set “Group by” to “Who must act”.
6. Select “Open document” in a row. “No access” means that you can see the document in the campaign but have no access to the project.

![The reporting campaign: documents by state and the list of documents that need attention](img/admin-howto/a09-campaign.webp)

**Result:** the summary covers all projects of the period, not only the ones you have access to.

**If it does not work:**
- “Reporting campaign” is missing from the menu. Your role has no permission to view the campaign.
- The summary is empty. The selected month has no projects. Switch the period with the arrows.
- Numbers show “—”. Some sheets are hidden from you, and a number would reveal them.

## A9.10. How to change the project window

Goal: change how many days after the end of the year the project still accepts edits and recalculation.

**Who can:** a role with the “Manage projects” permission (Project.Manage) and Manage-level access to the project.

1. Open the project card and the “General” tab, the “Project window” block.
2. Click “Change window…”.
3. Choose “As in the system” or “Own number of days” and enter the number.
4. Enter the “Reason” (required).
5. Read “What will change”: the last day of the window, the months whose state changes, the template windows that move.
6. Click “Save”.

**Result:** the window of the project moves, and the states of its months follow it at once. The change, with the reason, is in the change log of the project.

**If it does not work:**
- Saving is refused with a list of templates. Their own window is wider than the new window of the project: narrow it first (A9.11).
- The project is archived: its window cannot be changed.
- To change the default for all projects set to “As in the system”, use “System default…” in the same block (the “Manage projects” permission in general; a reason is required). Projects whose year has already ended keep their window.

## A9.11. How to set a template rule in a project

Goal: let the documents of one template take late edits differently from the rest of the project.

**Who can:** a role with the “Manage projects” permission (Project.Manage) and Manage-level access to the project.

1. Open the project card and the “Templates” tab.
2. In the row of the template, click “Change rule” (the “Rule” column).
3. Choose the rule: “As in the project”, “Monthly” (then choose the “Period policy”), “Whole window: year data” or “Whole window: all data”.
4. If needed, set the “Template window”: an own number of days from 0 to the project window.
5. If needed, choose what to do with “Closed periods after the year ends”: “As in the system”, “Reopen automatically” or “Keep closed”.
6. Save.

**Result:** the rule applies to this template in this project only. The “Rule” column shows the rule and the end of the template window.

**If it does not work:**
- The number of days is refused. The window of a template cannot be wider than the window of the project; extend the window of the project first (A9.10).
- “Change rule” is missing. The project is archived, or you have no Manage-level access.

## A9.12. How to prepare the project for the next year

Goal: get the draft of the next-year project with settings, templates, routes and access, and activate it when the new year is about to start.

**Who can:** a role with the “Manage projects” permission (Project.Manage) and Manage-level access to the project from which you create the draft.

1. Open the project card and the “Lifecycle” tab, the “Next-year project” block. If the system has already created the draft, it is shown there with the date and the author (“created automatically”).
2. If there is no draft, click “Create next-year project”, check the “Code of the new project” and click “Create draft”. The project must cover one calendar year.
3. Read the window “What was copied” and the list “Not copied” (for example, stream links to add by hand).
4. Open the draft. Under “Before activation, check” read the warnings: no templates, no approval routes, fewer stream links, no source project of documents for the year (A9.13).
5. When the draft is ready, click “Activate project…” on the “Lifecycle” tab.

**Result:** the next-year project is active. The draft had no documents and no data; the copy brings settings, templates in the same versions with their rules, approval routes, access, role scopes (with their own period bounds shifted by a year) and stream links. If you delete the draft, the system does not create it again: use the button.

To change the automatic creation, open the “General” tab, the “Next-year project” block: “Change year rollover…” for this project, “Year rollover system defaults…” for all projects (the “Manage projects” permission in general).

**Who is notified.** The letter about the created draft and the reminder go to the recipients of the project: the block “Year rollover notifications” (“General” tab, “Next-year project”): add users (“Add a user”) or roles, tick “Email” and/or “My tasks”, click “Save recipients”. An empty list means the system defaults (“Year rollover system defaults…”), then the project owner, then the holders of a role with the “Manage projects” permission. A user without an email address gets no letters; an inactive user is not notified.

**If it does not work:**
- The button is missing, and the block says the project does not cover a single calendar year. A next-year project is not created for such a project; clone it (A9.6).
- A project for that year already exists. The system did not create a draft; use the existing project.
- Warnings before activation do not block it; fix them if the data of the new year needs them.

## A9.13. How to set the source project of documents for a year

Goal: say from which project the calculation of an external stream takes document values for a given year.

**Who can:** a role that may set up streams (the same rights as for changing a stream). Others see the block read-only.

1. Open “External calculations”, choose the calculation and its “Settings” tab.
2. In the block “Source project of documents by year” click “Add year”, enter the year and choose the project. To replace a project, click “Change project” in the row of the year; to remove a record, click “Delete”.
3. Enter the “Reason” and confirm.

**Result:** the record is saved at once, separately from the “Save” button of the stream form, and goes to the log with the reason and your name.

**If it does not work:**
- The year has approved months. Return them to work first (A9.14).
- The window of the owner project is closed (strict PI stream rules). Extend the project window (A9.10).
- The project is not offered. The list shows only projects of that year that are available to you and not archived.

## A9.14. How to turn on strict PI stream rules and return a month to work

Goal: make the stream data of a project follow the project window, and correct an approved month.

**Who can:** strict rules — the “Manage projects” permission (Project.Manage) and Manage-level access to the project; returning a month — the permission “Return an approved stream month to work”.

1. Open the project card and the “General” tab, the “PI stream rules” block.
2. Click “Turn on strict rules…”. The dialog checks the stream links. If it lists streams that break the rule “one stream — one object”, leave each stream in projects whose dates do not overlap and that share a time zone, then check again.
3. Enter the “Reason” and click “Turn on”.
4. To return an approved month to work: “External calculations” → the calculation → the “Periods and rows” tab → “Return to work” on the month; enter the reason.

**Result:** the project follows the rules described in section A8.5 (“PI data under the project window”). The month returned to work is open again; the postponed changes of the source are applied by the next synchronization.

**If it does not work:**
- The rules cannot be turned on. The dialog lists the streams that break the rule.
- “Return to work” is missing or refused. You have no permission, the month belongs to no project, the window of the project is closed or the project is archived.
