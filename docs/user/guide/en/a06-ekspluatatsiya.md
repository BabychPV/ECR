<!-- audience: admin -->
# A6. Operations: jobs, change log, consistency, system health

This section describes the screens of the “Operate” group that show what is happening in the system: background jobs, the change log, the data consistency check and the general state.

The “Operate” group in the administrator’s left menu includes the items “Jobs”, “Change log”, “Consistency issues”, “Interface texts”, “Health” and “Notifications”. The menu scrolls, so the lower items are not visible at once.

![The scrolled administrator menu: all items of the “Operate” group](img/admin/admin-menu-operate.webp)

## A6.1. Jobs

![Jobs: the queue of background jobs with state and progress](img/admin/admin_jobs.webp)

Export, import, recalculations and nightly checks run in the background. A failed job explains the reason, and you can restart it.

- Buttons: “Refresh” and “Find a job by id”.
- Indicators: “running”, “queued”, “failed in 24 h”.
- Filters: “Search” (job, document or person), “Types”, “States”, “Project”, the check box “Only my jobs”.
- Under the filters it says: you can see your own jobs without the right to view system health, and the whole queue only with that right.
- Columns: “Job” (name, project and document), “Queued by”, “Started”, “Progress”, “State” (“Succeeded”, “Error” with the note “Attempt 4 of 4”, “Succeeded with issues”).

Only a failed job can be restarted. Someone else’s or a system job is restarted and cancelled by someone who has the right to run system jobs; your own job — by its author.

## A6.2. Change log

![Change log: tabs, filters, the “was → becomes” table](img/admin/admin_audit.webp)

The log records every change of every number: who, when, what it was and what it became. Nothing here can be changed or deleted.

- Tabs: “Cell changes”, “Structure changes”, “Security events”, “Workflow events”.
- Filters: the dates “From” and “To”, “Document”, “User”, “Origin”, “Row key”, “Column”, the check box “Late edits only”. For the row key and the column you need a document: all three together give the history of one cell. The “Clear filters” button clears everything.
- The “Show archive (older than 24 months)” button sets the interval to 90 days before the archive boundary: older changes are read from the audit archive and marked with the label “Archive” (the values and access rules are the same). The “Export CSV” button exports the table (up to 100,000 rows; to get more, narrow the filters).
- Columns: “Changed at”, “User”, “Document · cell”, “Was → becomes” (crossed out is the old value, the label “NEW” is the new value), “Origin” (“Typed by a user”), “Late”.

The audit log is kept for at least 120 months (the period is set on the “Session” tab of the “Security” screen, section A5.6). Cell changes older than 24 months are moved to the audit archive, but the “Archive” button shows them on the same screen.

## A6.3. Consistency issues

![Consistency issues: counters by severity, the list of checks of the last run, the table of findings](img/admin/admin_consistency.webp)

Every night (at 02:15 by default) and on request, ECR checks data integrity and calculation results against a set of rules. Each finding names its rule and leads to the right document or methodology.

- The “Run check now” button (you need the right to run system jobs).
- Indicators: “errors”, “warnings”, “info”.
- The “Rule” filter. Under it — the time of the last check.
- The block “Checks of the last run” lists all check rules (14 in the screenshot) and how many findings each gave.
- The table: “Severity” (“Error”, “Warning”), “What was found” (the text, the rule code and the links “Open document… period…”, “Open methodology…”), “Affected entity”, “Detected”.

The text of a finding is written by the nightly job and is not translated into other languages.

## A6.4. System health

![System health: the overall status, cards for the database, background jobs, sources and the recalculation worker](img/admin/admin_health.webp)

The screen answers the question: is ECR working right now. Some checks run automatically, and a warning appears only when something needs to be done.

- Next to the heading — the overall status (“Degraded”).
- Buttons: “Copy diagnostics” (a summary for support) and “Check now”.
- An orange banner names the first reason (“Database: attention needed”).
- Cards with the state and the response time: “Database” (the SQL Server edition, the mode, file groups, the reserve of partitions for the future, mode limits, the “Copy command for DBA” button), “Background jobs”, “Collection sources”, “Recalculation worker” and others.

The meaning of the statuses is explained in the server operations guide. The command that the “Copy command for DBA” button copies is run by the database administrator.

## Frequently asked questions

- **A job failed.** Open it in “Jobs”, read the reason and select restart. If that does not help, copy the diagnostics on the “Health” screen and pass them to support.
- **I know the entry exists, but I do not see it in the log.** It may be older than 24 months: turn on the “Archive” button.

Step by step: [A14. How to: operations](a14-kak-ekspluatatsiya.md)
