# The recalculation has the same settings in both processes

The settings of the recalculation were shipped in the file of the application only. The worker service, which does the work, did not know them. For one of them that mattered: with `Jobs:Recalculation:StepBudgetMs` (30 seconds) the months of a document are calculated one after another in one step; without it every month is a step of its own and reads the methodologies, bindings and links of the document anew.

Now both processes take the sections `Jobs:Recalculation`, `Recalculation`, `Calculations` and `Collection` from one source, so a whole document reads them once.

A cancelled job, an edit of a person and an approval are still noticed after every month. So is a methodology that is published while a document is being calculated: the months after it are calculated with the new version.

**After the update.** Nothing to do. The values are built into the worker, so it does not matter which files the folder of the application holds; `worker.settings.json` is replaced by the update as before. Values of the site keep their priority: the file in `%ProgramData%\ECR\config`, then the variables of the service `EcrWorker`. To have one month per step again, set `ECR_Jobs__Recalculation__StepBudgetMs=0` for that service and restart it.
