# Consistency check: fewer reads, only at night, a card of its own

- A key of the database that is switched on and trusted makes the search for rows without a table needless; the check skips it. A key that is missing, switched off or untrusted is a finding now, with the command that repairs it. Run that command in a maintenance window: it reads the whole table.
- The scheduled check starts by itself only inside the night window. The health page has a card that turns yellow when no check has finished for too long. The limit is `Jobs:ConsistencyCheck:OverdueAfterHours`, 48 hours by default.
- **Check before the update:** `Jobs:ConsistencyCheck:OverdueAfterHours` and `Calculations:SupersededPurge:NotDeletingAfterHours` take whole hours from 1 to 720. The service does not start with another value and names the setting. Until now a larger `NotDeletingAfterHours` was accepted.
