# A recalculation is not lost when it cannot be queued

A sheet could be approved with an old number when the queue refused the recalculation right after a change. The change now stores the
recalculation together with the data, for:

- rows and limits that a table takes from a permit;
- values written by the collection: source events, row windows, collected points and cell bindings, also in documents above the row limit
  of the automatic recalculation;
- the deletion of a source document that is read in any state. Before, nothing recalculated its readers.

Submit and approval of these documents wait until the recalculation is queued and done, and say so. A recalculation that was not queued is
queued again after a minute at most. Nothing else becomes slower, and the number of recalculations stays the same.

No action is needed for the update: no migration, no new rights.
