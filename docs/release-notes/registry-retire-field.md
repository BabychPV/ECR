# A published registry field can be retired

A field of a registry that is no longer collected can be taken out of use (the registry's definition screen), and brought back later. No value is changed: old entries keep the value and show it read only; new entries don't have the field, and new choices don't offer it.

**Refused** while something current reads the field: a script or formula methodology, a template formula or validation rule, a registry rule, a permit rule, a permit binding of a sheet, a lookup column of a source. The refusal names what reads it; "Used by" lists all. A library that reads the field from an entry handed to it counts for every registry with a field of that code, so such a retirement can be refused although the library is only used with another registry. A library function that takes the field name from its caller (a computed name) is stricter still: it blocks every retirement, and it can't be published once any field anywhere is retired; write the field name as plain text in it. A report data set that takes the field is named there and does not refuse.

**The check takes time, nobody waits for it.** The calculation scripts that are in force are read first; with many of them the first check can take a minute or more, and the screen says it is running. Only then is the registry locked for a short look at what may have changed. If new versions keep being published meanwhile, the field is not retired and the message says to try again.

**Not checked again after a retirement.** Three things can bring a retired field back into a calculation, and nothing says so at that moment:

- a draft methodology or template version given to a project after the retirement;
- an older version given to a project after the retirement;
- an approved month returned to work: its older version reads the field again, and entries made after the retirement have no value there. The confirmation before the return and the Issues list of the month name such fields.

Before doing any of these, look at the registry's retired fields; bring the field back if it is needed.

**After the update.** Two new empty columns on `cfg.RegistryFieldDef` (migration `RF01RetiredRegistryFields`); every field stays in use. No new database object, right or setting.
