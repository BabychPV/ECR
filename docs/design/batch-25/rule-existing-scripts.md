# Which existing methodologies change with F400 portion 1

Run [`rule-existing-scripts.sql`](rule-existing-scripts.sql) (read only, syntax of SQL Server 2016), once with `@LastDay` = last day of every open month.

## The rule

What portion 1 does (design-f400.md): the thing a registry function asks for **exists but is hidden** in that month (permit or variant is a draft, ended, or not yet in force) → instead of a number the row gets a reason.

A version **can change** if all of these hold:
1. It can be taken by a calculation: status published or deprecated, with a date. (`Methodology.VersionOn` takes both; an older version still calculates older months.)
2. Its text, **or the text of a library it imports, also through another library**, calls `REGSUM` or `REGCOUNT`. Only these two give 0 today when nothing is found. `REGAVG`, `REGMIN`, `REGMAX` give blank and will give blank with a reason: no number changes.
3. The call has a condition `ROW.<owner> == <expression without ROW>`, where `<owner>` is the link that makes the row a **part of** the owner (`RelationKind` 1: row of a permit table, component of a variant), and the expression gives either
   - an owner that is **hidden** on the last day of the month (with `registry as of`: on the date of the row): 0 → a reason; or
   - **nothing** (no permit or variant chosen in the row): 0 → no value, like `REGFIND` with an empty key.

   A plain link to a hidden entry gives `#REF` already today, not 0.

A version **does change in a month** if a row of that month really asks for such an entry. No query over texts can say that: only the comparison run of portion 1 can (before the switch is turned on, see the design).

What stays as it is: a visible owner without a matching row (a component missing in the composition = 0), `x ? y : 0` written by the author, x/0 = 0 in Legacy mode, formulas of template cells.

## Reading the answer

- **Part 1**, one row a version. `ZeroCanBecomeReason = 1` is the list for the owner (rule 1 and 2). `TableZero = 1` alone concerns portion 2 (`Sum`/`Count`/`Any` over a table the document does not have), not portion 1. `ColumnsFilled = 0` and `PiCalculations = 0`: nobody uses it, except as a library.
- **Part 2**, rule 3 as far as data can tell: how many hidden owners exist on `@LastDay` that have rows in the registries the version reads. A version of part 1 without a row here changes in that month only where the row has chosen no owner, with the exceptions below.

## What the query cannot see

1. Names in comments and texts: `// REGSUM was here` is found. Look at the text.
2. The shape of the condition (rule 3). A condition like `ROW.PERMIT.Permit_Number == "N-1"` is not provable: portion 1 keeps its 0 and adds a note.
3. Part 2 uses `cfg.RegistryUse`; a version published before the uses were recorded has them only after the start-up completion (`MethodologyRegistryUseBackfill`). Empty `RegistriesRead` with `ZeroCanBecomeReason = 1` = check by hand.
4. Part 2 looks at the version's **own** text. Versions found only through a library are in part 1 (`WhereFound` = "library ..."): take the registries of the library.
5. Part 2 sees one step. A variant that is visible itself but belongs to a hidden flow (owner of the owner, `VisibleWithCompositionParents`) is not counted.
6. Entries deleted for good, and an entry number typed into a cell that never existed: also "hidden", not counted.
7. Which version of a library is taken in a month: all published and deprecated ones are searched, so the list may be too long, not too short. Libraries deeper than 8 levels are not searched.
8. Previews and test cases of drafts change by the same rule; drafts are not in the list.
9. Rows of documents in which no permit or variant is chosen (second case of rule 3): only the comparison run finds them.
10. The program chooses between two versions of one date by the version number (`MethodologyVersionKey.Currency`); part 2 shows both.

## How it was checked

Both parts ran on the real schema (local, `EcrMeasNew`, no rows to find there: names and syntax only; the server is newer than 2016, the syntax was kept to 2016 by eye). The same text ran on invented data in temporary tables: own text, through two libraries importing each other, replaced version, formulas, draft (left out), `regsumx` in lower case (left out), owner draft / ended / ending on the last day / not yet / visible / deleted: the answers were the expected ones. Not proven: run time on the stand (part 1 reads every script text once; part 2 seeks by `IX_RegistryValue_ValueRef`).
