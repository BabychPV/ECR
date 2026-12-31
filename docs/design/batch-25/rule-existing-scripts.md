# Which existing methodologies change with F400 portion 1

Run [`rule-existing-scripts.sql`](rule-existing-scripts.sql) (read only, syntax of SQL Server 2016), once with `@LastDay` = last day of every open month.

## The rule

What portion 1 does (design-f400.md), once its switch is on: the owner a REGSUM asks for **is chosen but hidden the whole month** (permit or variant is a draft, ended before the month, or not yet in force) → instead of 0 the row gets a reason. With the switch off no number changes, only notes appear.

A version **can change** if all of these hold:
1. It can be taken by a calculation: status published or deprecated, with a date. (`Methodology.VersionOn` takes both; an older version still calculates older months.)
2. Its text, **or the text of a library it imports, also through another library**, calls `REGSUM`. `REGCOUNT` gives 0 too when nothing is found, but keeps its number and gets a note (decision 1a). `REGAVG`, `REGMIN`, `REGMAX` give blank and will give blank with a reason: no number changes.
3. The call has a condition `ROW.<owner> == <expression without ROW>`, where `<owner>` is the link that makes the row a **part of** the owner (`RelationKind` 1: row of a permit table, component of a variant), and the expression gives an owner that is hidden on **every day** of the month (with `registry as of`: on the date of the row).

   Not chosen, or in force on some days only: the number stays, with a note.

   A plain link to a hidden entry gives `#REF` already today, not 0.

A version **does change in a month** if a row of that month really asks for such an entry. No query over texts can say that: only the comparison run of portion 1 can (before the switch is turned on, see the design).

**Also through a condition:** in `REGSUM(…) > 0 ? y : 0` the reason of the condition becomes the result (`Evaluator.Conditional`), so not only the sum but every expression over it changes. `REGCOUNT(…) > 0 ? y : 0` stays.

What stays as it is: a visible owner without a matching row (a component missing in the composition = 0), x/0 = 0 in Legacy mode, formulas of template cells.

## Reading the answer

- **Part 1**, one row a version. `ZeroCanBecomeReason = 1` is the list for the owner (rule 1 and 2). `CountGetsNote = 1`: REGCOUNT, no number changes. `TableZero = 1` alone concerns portion 2 (`Sum` over a table the document does not have), not portion 1. `ColumnsFilled = 0` and `PiCalculations = 0`: nobody uses it, except as a library.
- **Part 2**, rule 3 as far as data can tell: how many hidden owners exist on `@LastDay` that have rows in the registries the version reads. A version of part 1 without a row here does not change in that month, with the exceptions below.

## What the query cannot see

1. Names in comments and texts: `// REGSUM was here` is found. Look at the text.
2. The shape of the condition (rule 3). A condition like `ROW.PERMIT.Permit_Number == "N-1"` is not provable: portion 1 keeps its 0 and adds a note.
3. Part 2 uses `cfg.RegistryUse`; a version published before the uses were recorded has them only after the start-up completion (`MethodologyRegistryUseBackfill`). Empty `RegistriesRead` with `ZeroCanBecomeReason = 1` = check by hand.
4. Part 2 looks at the version's **own** text. Versions found only through a library are in part 1 (`WhereFound` = "library ..."): take the registries of the library.
5. Part 2 sees one step. A variant that is visible itself but belongs to a hidden flow (owner of the owner, `VisibleWithCompositionParents`) is not counted.
6. Entries deleted for good, and an entry number typed into a cell that never existed: also "hidden", not counted.
7. Which version of a library is taken in a month: all published and deprecated ones are searched, so the list may be too long, not too short. Libraries deeper than 8 levels are not searched.
8. Previews and test cases of drafts change by the same rule; drafts are not in the list.
9. The program chooses between two versions of one date by the version number (`MethodologyVersionKey.Currency`); part 2 shows both.

## How it was checked

Both parts ran on the real schema (local, `EcrMeasNew`, no rows to find there: names and syntax only; the server is newer than 2016, the syntax was kept to 2016 by eye). The same text ran on invented data in temporary tables: own text, through two libraries importing each other, replaced version, formulas, draft (left out), `regsumx` in lower case (left out), owner draft / ended before the month / ending within it (left out) / not yet / visible / deleted: the answers were the expected ones. Not proven: run time on the stand (part 1 reads every script text once; part 2 seeks by `IX_RegistryValue_ValueRef`).
