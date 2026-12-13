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
   - “Period policy” — the rule for opening and closing months (see A9.5).
4. Click “Save”.

![The “New project” dialog with the fields “Code”, “Name”, “Reporting period”, “Site time zone (IANA)”, “Template version” and “Period policy”](img/admin-howto/a09-project-new-dialog.webp)

**Result:** the project appears in the list with the status “Draft”. To start the reporting year, open the project and activate it on the “Lifecycle” tab (see A9.6).

**If it does not work:**
- A field marked with an asterisk is empty. “Save” does not work without it.
- The code is already in use. A project code must be unique.
- The template version you need is not in the list. Publish the version first (section [A10](a10-kak-shablony.md)).

## A9.2. How to open a project card

Goal: go to the settings of a specific project.

**Who can:** a role with the “Configure periods” permission (Period.Configure), for example “Period administrator”.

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

## A9.4. How to pin the current period

Goal: make the chosen month the current one for everyone in the project, even if the calendar would choose an earlier open month.

**Who can:** a role with the permission to configure periods.

1. Open the project card and the “General” tab.
2. In the “Current period” block, click “Pin current period…”.
3. In the dialog, choose “Month to pin” and enter a “Reason”. Both fields are required.
4. Click “Make current”.

![The “General” tab of the project card with the “Current period” block and the “Pin current period…” button](img/admin-howto/a09-project-general.webp)

**Result:** the current period of the project is the chosen month, and the calendar stops choosing the current month by itself. Pinning does not open or close months.

**If it does not work:**
- The current period is still the old one after pinning. Check that the dialog closed without an error, then refresh the page.
- The automatic mode stays on. To return to automatic mode, close the earlier open months on the “Periods” tab.

## A9.5. How to set up a period policy

Goal: set how many days after the start of a month it opens, moves into the grace period and closes.

**Who can:** a role with the permission to configure periods. Policies are shared by all projects that use them.

1. Open the project card and the “General” tab.
2. Click “Manage period policies…”.
3. In the table, for the policy you need (for example `ECR-Standard` or `LAND_OPEN`), change “Open offset (days)”, “Grace offset (days)” and “Hard-close offset (days)”. How long after the year ends the project accepts late edits is set separately, in the “Project window” section of the project settings.
4. Click “Save” in that policy’s row.
5. Below the table, check the dates for each month of the project, which are recalculated from the values you entered.

![The “Manage policies” dialog with the offset columns, the “Used by” column and the date preview](img/admin-howto/a09-period-policies.webp)

**Result:** the new timings apply to all projects that use this policy. The states of the months are recalculated automatically every 10 minutes.

**If it does not work:**
- A change affected another project. Look at the “Used by” column before saving: the policy may be shared.
- The dates in the preview do not match your regulation. The values are set by the customer; check them against the regulation before saving.

## A9.6. How to clone a project for the next year

Goal: create a new draft project with the same templates, settings and approval route.

**Who can:** a role with the permission to configure periods.

1. Open the project card and the “Lifecycle” tab.
2. Click “Clone project…”.
3. In the dialog, enter the “Code” of the new project and click “Clone project”.

![The “Clone project” dialog with the “Code” field and a note that data is not copied](img/admin-howto/a09-clone-dialog.webp)

**Result:** a new draft project is created. Registries, settings and the sheet composition are copied. Documents and entered values are not copied.

**If it does not work:**
- The “Clone project…” button is unavailable. Check the permission to configure periods.
- The code is already in use. Choose another code.
- The clone is not active. Activate it on the same “Lifecycle” tab (“Activate project…”) when you are ready to start the reporting year.

## A9.7. How to set the project approval route

Goal: set who approves submitted sheets of all templates of the project, and in what order.

**Who can:** a role with the permission to configure periods. The route can be overridden for a single template (“Edit exception” in the same table).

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
3. Read the “Documents by state” block: the number of documents in “Draft”, “Submitted”, “Rejected” and “Approved”.
4. Read the “Holding up the campaign” block: how many projects are “Overdue”, “At risk”, “In progress” and “Done”.

![The reporting campaign: documents by state and the “Holding up the campaign” block](img/admin-howto/a09-campaign.webp)

**Result:** the summary covers all projects of the period, not only the ones you have access to.

**If it does not work:**
- “Reporting campaign” is missing from the menu. Your role has no permission to view the campaign.
- The summary is empty. The selected month has no projects. Switch the period with the arrows.
