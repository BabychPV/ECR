# The health page answers while report views are rebuilt

- While the report views are rebuilt (after an update or a published template), the check `reportdatasets` waited until the end of the build, and `/health/ready` with it, sometimes for more than a minute. A monitor could take the service for dead.
- The check now waits 2 seconds at most. Then it says that the state of the report dataset views is not known at the moment and stays green, because nothing is broken. The next check asks again. The application log has a warning with the time since when the state is not known.
- If the state stays unknown for longer than the longest build may take (30 minutes), the check turns yellow: then something else holds the views, for example a transaction that somebody left open.
- Many calls at the same time share one answer, which is at most 5 seconds old, as with the checks `db`, `jobs`, `sources` and `worker`.
- Any other failure to read the state is still shown in yellow. A build of the views that fails or takes too long is shown by the check `reportviews`, as before.

For the administrator: nothing to set, no new rights. During a build `/health/ready` may take about 2 seconds; a monitor that gives up earlier needs a longer limit.
