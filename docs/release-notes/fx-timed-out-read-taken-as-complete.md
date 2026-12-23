# A source read that ran out of time is never taken as complete

**Fixed.** When the synchronisation of a calculation stream stopped waiting for the source, the read it had cancelled could still end in the same moment and be taken as a good one. If the source driver ends the rows of a cancelled query without an error, a part of a month would have been stored as the whole month: missing events not added, stored events that were not in the part deleted. Approved months were never changed.

Now a read that was cancelled is a timeout whatever it returns: the month is read again in smaller parts, or the synchronisation stops with the message that the source did not answer in time and where it goes on. Nothing is written or deleted from such a read.

**After the update.** Nothing to do. No migration, no new right, no new setting.
