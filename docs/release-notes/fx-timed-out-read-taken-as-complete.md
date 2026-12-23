# A source read that ran out of time is never taken as complete

**Fixed.** When the synchronisation of a calculation stream stopped waiting for the source, the read it had cancelled could still end in the same moment and be taken as a good one. If the source driver ends the rows of a cancelled query without an error, a part of a month would have been stored as the whole month: missing events not added, stored events that were not in the part deleted. Approved months were never changed.

Now a read that was cancelled is a timeout whatever it returns: the month is read again in smaller parts, or the synchronisation stops with the message that the source did not answer in time and where it goes on. Nothing is written or deleted from such a read.

The same holds for a stream whose query is read by whole intervals: such a read now has the time limit of a chunk too (`PiSqlClient:SyncChunkTimeoutSeconds`, 300 s), with a message of its own. A driver that never returns from its cancel call no longer holds the synchronisation and the lock of the source.

The messages of such a stop now say what to do when it repeats: which setting the administrator raises, or that a restart of the service frees a source whose cancelled read never ends. For a PI source two limits work together and the lower one applies: `PiSqlClient:SyncChunkTimeoutSeconds` and `PiSqlClient:EventQueryTimeoutSeconds`, both 300 s unless set.

The timeouts of the source catalogue, the probe, the stream preview and PI Web API say the same: what happened, why, and what the administrator changes.

- Catalogue, probe and preview: `Integration:CatalogTimeoutSeconds` (10 s unless set; values above 60 count as 60; a preview waits at least 30 s, a trial read of a month 60 s).
- PI Web API: one attempt waits 30 s, and no setting changes that. The message asks to check the server and the network, and for a data collection to lower `Collection:ChunkDays`.

**After the update.** Nothing to do, unless whole intervals are known to need more than 300 s and only the query timeout of the source was raised: then raise `PiSqlClient:SyncChunkTimeoutSeconds` as well. No migration, no new right, no new setting.
