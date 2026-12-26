# A document says that it was calculated with a wrong gas composition

A gas composition whose components do not add up to 100 %, or that has no components, is saved with a mark and used by the calculation. So far only the page "Gas composition" said so; a document whose numbers come from it looked right.

Now such a document has a warning in Issues: which composition it is (stream, case, first day of the version), what it added up to at the last calculation, and what to do. It is one line for each composition, however many rows and tables read it; in a document of the whole year it names the months. The document list and the dialogs of submission and approval count it. It blocks nothing: the calculation, the submission and the approval go on as before.

Only a composition the calculation has really read is named, with the deviation allowed by the rule of the registry of cases. Of one table up to 20 are named, the others are counted. A person without the right to see gas compositions reads that there is one and its sum, but no name.

The line goes with the next calculation after the correction. An approved month keeps its numbers and its line.

**What it does not see.**

- A changed allowed deviation starts no recalculation: the line is as it was at the last calculation.
- An empty composition has no rows. A formula that looks a composition up finds it empty and is reported; one that goes through the whole list of components never meets it.
- Formulas of the template itself that read a composition: only methodologies are watched.
- A table whose methodology has no rules for rows keeps no findings of a calculation, this one included.
- Documents calculated before the update say nothing until their next calculation.

**After the update.** No migration, no new right, no new setting.
