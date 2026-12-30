# Jobs that the service was running when it stopped

**A job that was running comes back.** When the service ends while a job runs, the next start queues the job again. The pause before it grows each time. When the service has ended five times while the same job ran, the job is no longer started by itself: it stays in the list of jobs as failed, with the reason, until a person starts it again or cancels it. An ordinary stop, or a database that does not answer, is not counted.

**Several servers.** A job of another server is queued here only when that server has not been heard of for 30 minutes. If that server had only lost the database, it carries on with its jobs, the running and the waiting ones, and the list says so again within a minute. If its job was queued elsewhere in the meantime, it does not write its result into the list. The numbers are the same either way: such a job may run twice.

**Removing events that are missing in the source.** A confirmation now names exactly the events that were shown. If others are missing when the job runs, it asks again and says why.

**For programs that call the interface.** `POST /api/v1/sources/{id}/source-events/sync` with `confirmRemovals` needs the new field `rows`, as it came in `eventRemovalBlocked.perMap`. Without it nothing beyond the limit is removed, and the answer has `withoutRows: true`. The same holds for a confirmation that was waiting in the queue during the update: it has to be given again.

**Before going back to the previous version.** Look in the list of jobs for failed ones with the reason that the service stopped too often while they ran. Start them again and wait for them, or write them down: the previous version drops them without a word.

No migration, no new right, no new setting.
