# Open decisions of the owner, F399 and F400

| # | Question | Recommended |
|---|---|---|
| 1 | What a row gets when the permit or variant is not there | **None chosen:** existing versions keep 0 with a note; in new ones the author says whether it is required (`required`: a reason, `optional`: 0 with a note). **Chosen but hidden** the whole month: a reason instead of 0, in both modes, only after the comparison and the switch; ended within the month: the number stays, with a note. **Component missing** in a visible composition: 0 with a note |
| 1a | REGCOUNT (also `Count`, `Any`) used to ask "is there any?" | Keeps its number: "0 in force" is a true answer; a note if something was hidden. A reason there would break the tests of existence authors have written |
| 2 | May an author say "if it is not there, take 0"? Until now errors cannot be caught in methodologies | Yes, `IfAbsent`, by the cause "not there", not by `#N/A` in general |
| 3 | A computed name of a template or registry | Only from a closed list in the script; open names refused |
| 4 | Documents of another project in a script | No; only the same project, as with DOCVALUE |
| 5 | Permits in a report: one row, or one row for every month in force | Both, "one row" offered first; the author chooses |
