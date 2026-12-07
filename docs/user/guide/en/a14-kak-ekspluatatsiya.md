<!-- audience: admin -->
# A14. How to: operations

Step-by-step recipes for the “Operate” group: background jobs, the change log, consistency issues and the system health. The screens are described in section [A6](a06-ekspluatatsiya.md).

## A14.1. How to find a background job and restart a failed one

Goal: find a job (export, import, recalculation, nightly check) and understand why it did not complete.

**Who can:** a role with the permission to view the system state and the job queue (“View system health”). Your own jobs are visible without it.

1. Open “Jobs” in the “Operate” group.
2. Find the job in one of the ways:
   - enter the identifier in the “Find job by ID” field;
   - choose “Types”, “States” or “Project” in the filters.
3. To see only your own jobs, turn on “Only my jobs”.
4. Open a job with the state “Failed”. It explains the cause.
5. After the cause is fixed, restart the job with the restart button in its row.
6. Click “Refresh” to see the new state.

![The “Jobs” screen: search by ID, the filters “Types”, “States”, “Project”, “Only my jobs” and the list of jobs](img/admin-howto/a14-jobs.webp)

**Result:** the job has completed or is queued again, and its result is visible in the list.

**If it does not work:**
- You cannot see the job. Without the queue permission you see only your own jobs: turn on “Only my jobs” or check the role.
- The job fails again. The cause in the job description has not been fixed. Do not restart it until the cause is clear.

## A14.2. How to check background job errors for the last day

Goal: quickly see whether there are failures worth investigating.

**Who can:** a role with the “View system health” permission.

1. Open “Jobs”.
2. Look at the counters above the list: “running”, “queued” and “failed in the last 24 h”.
3. If the failure counter is not zero, choose “States” and keep only the failed jobs.
4. Investigate each job as in A14.1.

**Result:** you see which jobs failed in the last day.

**If it does not work:**
- The counter does not update. Click “Refresh”.

## A14.3. How to find a change in the log

Goal: understand who changed what, when, in a cell, a row or the structure.

**Who can:** a role with the “View security audit” permission (Security.ViewAudit).

1. Open “Change log” in the “Operate” group.
2. Set the period “From” and “To”.
3. Choose the filters: “Document”, “User”, “Source”, “Column”. For the history of one cell you need the document, the row key and the column together.
4. To see only late edits, turn on “Late edits only”.
5. To reset the filters, click “Reset filters”.
6. Read the columns “Changed at”, “User”, “Document · cell”, “Was → became” and “Source”.

![The change log: the “From” and “To” fields, the filters “Document”, “User”, “Source”, “Column” and the “Was → became” column](img/admin-howto/a14-audit.webp)

**Result:** you find the change with its old and new value. The log cannot be edited or deleted.

**If it does not work:**
- The change is not in the list. Check the period and reset the filters.
- You need an old record. Records older than 24 months are in the archive; open “Archive (older than 24 months)”.

## A14.4. How to export the log to CSV

Goal: pass the log to an auditor or attach it to a review.

**Who can:** a role with the “View security audit” permission.

1. Open “Change log” and set the filters (A14.3).
2. Click “Export CSV”.
3. Save the file.

**Result:** a CSV file with the selected records.

**If it does not work:**
- The “Export CSV” button is unavailable. Your role has no permission to view the log.
- The file is empty. The filters are too narrow: reset them and export again.

## A14.5. How to run a consistency check

Goal: check the data and the results of calculations against all rules outside the nightly run.

**Who can:** a role with the “View system health” permission.

1. Open “Consistency issues” in the “Operate” group.
2. Click “Run check now”.
3. Wait for it to finish and look at the counters: “errors”, “warnings” and “info”.

![The consistency issues: the “Run check now” button, the counters of errors, warnings and the list of rules of the last run](img/admin-howto/a14-consistency.webp)

**Result:** a list of rules with the number of issues for each. The check also runs automatically every night.

**If it does not work:**
- The check does not start. Try later: the nightly run may be in progress.
- The error counter does not drop after a fix. Run the check again.

## A14.6. How to work through an issue

Goal: find the record that an issue refers to and correct it.

**Who can:** a role with the “View system health” permission and the permission to change the affected document.

1. Open “Consistency issues” and find a rule with a non-zero counter.
2. Read the name of the rule: it describes what does not match (for example, “Cell refers to a missing registry entry”).
3. Open the issue: it leads to the affected record or cell.
4. Correct the data in the document or in the registry and run the check again (A14.5).

**Result:** the issue disappears from the list after the repeated check.

**If it does not work:**
- The issue does not lead to a record. Check that the rule relates to your project.
- You cannot fix it because of your permissions. Pass the issue to the document owner.

## A14.7. How to check the system health

Goal: find out whether ECR is working, and collect diagnostics for support.

**Who can:** a role with the “View system health” permission. Details are visible to administrators.

1. Open “Health” in the “Operate” group.
2. Read the overall status: “Operational”, “Partially operational” or “Down”. A warning appears only when something needs attention.
3. Check the sections: “Database”, “Background jobs”, “Collection sources”, “Recalculation worker”, “Report views (SSRS)”, “Report datasets (SSRS)”, “Time zone database”, “Transport (HTTPS)”.
4. Click “Check now” to refresh the state.
5. To pass the diagnostics on, click “Copy diagnostics”. For questions to the database administrator, click “Copy command for DBA”.

![The system health: the overall status, the check sections and the “Check now” and “Copy diagnostics” buttons](img/admin-howto/a14-health.webp)

**Result:** you see which parts work and which need attention. The diagnostics are copied to the clipboard.

**If it does not work:**
- The “Database” section needs attention. Copy the diagnostics and pass them to the database administrator.
- The status does not change after a fix. Click “Check now”.
