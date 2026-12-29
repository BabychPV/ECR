# SQL Server 2025: a report query is compiled once

- On SQL Server 2025 the first reads of a large report view could each take 7-12 s, because the server compiled the same query 4-5 times. The cause is the database setting `CE_FEEDBACK_FOR_EXPRESSIONS`, which is on by default there.
- The deployment (`06-rcsi.sql`) now switches it off in the ECR database, only if the server knows the setting and it is not off yet. Older versions of SQL Server are not touched. A second deployment changes nothing.
- The change empties the plan cache of the database once: the first queries after the update compile their plans again.
- Right: `ALTER ANY DATABASE SCOPED CONFIGURATION`, which the deploying `db_owner` has. The service account needs no new right.
- Back on, until the next deployment: `ALTER DATABASE SCOPED CONFIGURATION SET CE_FEEDBACK_FOR_EXPRESSIONS = ON;`. When you return to the previous version, the setting may stay off.
- `/health/db` shows the state as information; it does not change the status.
