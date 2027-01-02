# Methodology script editor: suggestions from the whole system

- The list shows tables of templates, registries, permits, gas composition, PI calculations and results of methodologies, by code and by name in any language. Choosing an entry inserts a text that compiles.
- What a script cannot use yet stands last, crossed out, and its card says why. Choosing it changes nothing. A permit is read with the functions of registries: the card names its code.
- In `REGSUM("` and the other functions of registries the codes of registries are offered, after `ROW.` the fields of that registry, after `rows from TEMPLATE.` the tables of the template.
- In `STREAMVALUE("` the codes of PI calculations are offered, in its other names the columns of the source. The card warns when a call without a key would read the newest row of any object.
- The card says what one row is, how the thing is bound to time, its key and its fields with units. The same card appears under the mouse.
- The check of a script names a registry, a PI calculation, a source template, table or row that does not exist; such a version is not published. Before, the editor said "No problems found" and every row got nothing. Published versions go on as they are.
- After a mistake in a name the message names the closest ones.
- The keys are written under the editor. After Esc, Tab leaves the editor; Ctrl+M switches this for good.
- A person sees only what they may see elsewhere. Nothing to do for the administrator: no new rights, no settings.
