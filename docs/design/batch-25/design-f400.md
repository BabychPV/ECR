# F400: a script can ask for anything the system has

**What is missing today** (read in code, touches-f400.md): other documents only through DOCVALUE (one kind of template, the month calculated); permits and gas only if one knows the registry codes behind them; a hidden permit gives 0 without a word; the editor suggests none of it.

## The language: one sentence for every source

The declaration `table Alias = [Template.]Table;` and the aggregates stay. They get a wider right side; nothing else is new to learn:

```ecr
rows from FUEL;
source Limits = permit("AIR_PERMIT").table("LIMITS") of row.Permit required;
source Gas    = gas.components of row.Stream, variant row.Variant optional;
source Water  = document("WATER_YEAR").table("INTAKE") month period.Month - 1;
source Flare  = pi("FLARE_EVENTS");
source Boiler = registry("BOILER");

var limit = Sum(Limits.Value where Limits.Substance == "NOx");
var h2s   = IfAbsent(Sum(Gas.MolPercent where Gas.Component == "H2S"), 0);
```

`document` means a document **of the same project** (rule AC-10 of DOCVALUE). `gas` goes by role, not by code. DOCVALUE, STREAMVALUE and REG… stay for good.

- **Owner:** `required` or `optional` must be written wherever an owner comes from the row; publication refuses the sentence without it (the mock-ups were drawn before this word). Not chosen: `required` gives a reason, `optional` gives 0 with a note.
- **Which document (H4),** when the project may have several of the template: publication demands `where header.Well == row.Well` (exactly one: none or two found = a reason that names them) or the word `all` (every document, at most 500, above that a reason). Neither written = refused.
- **State of the source (H4):** the setting of the source template (`DocumentSourceState`) decides, as for DOCVALUE. With "approved only" an unapproved month gives the reason "March is not approved"; with `all`, one such document makes the whole sum a reason, never a part of a sum.
- **Units:** `Sum` over a column with different units is refused at publication where the units are known (`UnitChecker` does so for columns). Where each entry carries its own unit: a reason naming both units; in REGSUM of existing versions only a note.

## No silent zeros

| What happened | Today | Then |
|---|---|---|
| The chosen permit or variant is a draft, or in force on **no day** of the month | 0 | no value; "Permit N-1 ended on 14.05, before June. Extend it, or choose the one in force" |
| It was in force on some days only (ended on the 15th) | 0 | REGSUM: **stays 0**, with a note "in force until 14.06, not counted; divide the month". `source … permit`: see "Split month" |
| Nothing is chosen in the row | 0 | existing REG… calls: **stays 0** with a note; `source`: as the author wrote, `required` or `optional` |
| The owner is visible, no row fits (component not in the composition) | 0 | **stays 0**, with a note "H2S is not in variant Summer, counted as 0" |
| The document has no such table | 0 | `Sum`: no value, with the reason (portion 2) |
| REGCOUNT, `Count`, `Any` | 0 / false | **keep the answer**, with a note if something was hidden: they ask "how many are there in force", and 0 is true. Tests of existence go on working |
| `x ? y : 0` where the condition uses REGSUM | y or 0 | the reason: an error in a condition is the result (`Evaluator.Conditional`). With REGCOUNT nothing changes |

**Causes (H8).** `RegistryMiss` carries registry and key, no cause today. It gets one from a closed list: draft, ended, not yet, not chosen, no table, no document, two documents, not approved, no name in the list. `IfAbsent(x, 0)` catches a value **that carries a cause of this list except "two documents" and "not approved"**, never the text `#N/A`: a missing constant, REGONE with two rows, `#REF`, `#DIV/0!` pass through. Test: `IfAbsentTests.A_missing_constant_is_not_caught`.

Hidden entries are in memory when the snapshot is built, so a cause costs no command. If a condition cannot tell hidden from absent, the 0 stays and the note says so. Notes: one line per table and cause with a count, like `CompositionSum`. Only methodologies change; cell formulas use the same class (`RegistryForms`) and are held by a test.

## Split month and date in force (H5)

Today the calculation does not read the permit history of a row (`doc.PermitSegment`, `doc.CellPermitPart`): it sees one permit for the month. For `source … permit(…) of row.Permit`:
- by default the values are those of the **last day of the month on which the permit was in force**, with a note "in force until 14.06"; no day at all = a reason;
- `each part`: the row is calculated once for every part of its month: permit and days from the history, amounts from the parts. The result is the sum, and the parts are stored as results by permit are today (F200). If an amount is not divided yet: a reason "divide 320 m3 between N-1 and N-2", no guess by days;
- `on row.DATE` takes the permit's values on that date (as `registry as of`, for one source).

A change in the history of a row or header (new "from" date, removed one, changed parts) marks the months of that document from that date on, up to the next segment, by the same path as an edit of the cell.

## Dependencies: found and watched

- **Names of sets are known at publication**: template, table, permit type, registry, stream are literals. Each writes its use (`cfg.RegistryUse`, `cfg.FormulaDependency`); the graph orders the calculation.
- **One list of sources (H2).** Today readers are found by the word DOCVALUE: SQL `LIKE` in `MethodologyRegistryEdges`, `DirectSourceProjectCheck`, `SourceEmptyMonths`, `SourceReadEdgesBackfill`; `MethodologySourceChecks` and `DependencyGraphProvider` walk the parsed text, but know only DOCVALUE. Then: the compiled script (and the parsed formula) gives one list `SourceReads` (kind, code, table, columns, offset of the month), stored at publication; all six read it. Guard: `SourceReadsGuardTests.No_file_outside_the_compiler_looks_for_a_function_name_in_a_text`.
- **Offset of the month (H1).** `MethodologyDocumentRead` always says "same month". It gets the offset: `month - 1` read in April marks **April** when March changes. The same offset goes to graph, marks, submit gate (April waits for March) and the check for empty months. An offset not provable = all months of the year.
- **PI (H3).** Stream edges exist only for calculations of PI events (`CalcSubjectInputEdges`). A document script with `pi(…)` or STREAMVALUE gets a stored edge of its own kind; a new run of the stream marks the months whose events changed.
- **Cycles (H6).** A ring of reads is allowed only if a turn of it goes to a strictly earlier month (own total of last month); same month or later = refused at publication, naming the ring. Price: an edit in January recalculates that document month by month up to December, at most 11 more runs, one job in the order of months, and it stops at the first month whose numbers did not change. An approved month is not recalculated: the next one reads its stored number. The publishing dialog says "one edit in January: up to 11 more months".
- **What cannot be known before the run:** *which* entry, row or month is asked, when that is computed (`of row.Permit`, `REGFIND(…, key)`), and which member of a list a computed name picks. No text can tell this; it depends on the data.
- **How it is watched then:** by the whole set, never less. A change of any entry of the registry recalculates its readers of that month or year (`ScriptRegistryScopes`: not proven = all months). This recalculates too much, never too little. **Narrower where it can be proven:** if the owner comes from a column of the row (`of row.Permit`), an edit of that permit marks only the documents and months whose rows hold it (seek by `IX_CellValue_RegistryEntry`). For the rest the price stands and is shown at publication: "each edit of this registry recalculates all open months of N documents". The run also writes down what it really read, only to explain a number, never to skip a recalculation.
- **A computed name of a set** needs its closed list: `document(row.Kind) one of ("WATER_YEAR", "FUEL_YEAR")`. All of the list are loaded and watched. A name outside it: a reason in the row. Without a list: publication refuses and says to add one (today every computed registry code is refused).

## Portions (each at most 800 lines, own way back), in this order

| # | What | Red test first | Price: commands for 1 / 1,000 rows |
|---|---|---|---|
| 1 | Causes; hidden owner → reason in REGSUM; notes; `IfAbsent`; the switch, **off**; the comparison run | `HiddenOwnerReasonTests.A_permit_not_in_force_on_any_day_gives_a_reason`, `…A_permit_that_ended_on_the_15th_keeps_the_number_with_a_note`, `…A_count_keeps_its_zero`; guard: `Cell_formulas_keep_their_answers` | +0 / +0 (snapshot: 5 / 5, read in code) |
| 2 | `Sum` over a table the document lacks → reason; notes for `Count`, `Any`; same switch | `TableAbsentReasonTests.A_sum_over_a_table_the_document_does_not_have_is_no_zero` | +0 / +0; notes 1 insert in a set |
| 3 | Catalogue (catalogue.md) | `SystemCatalogueTests…` | ≤ 6 for 1 or 50 addresses |
| 4 | Suggestions and hover in the editor (critique.md) | web: `offers the tables of a permit after permit("…").` | 1 request, cached |
| 5 | `source … permit`, `registry`, `gas`; `required` / `optional`; units; narrower marks | `SourceDeclarationTests.An_owner_without_required_or_optional_is_not_published`, `…A_sum_over_two_units_gives_a_reason`, `…An_edit_of_a_permit_marks_only_the_documents_that_hold_it` | +0 / +0; marks 1 / 1 |
| 6 | Split month, `on` a date, marks from the history | `SplitMonthTests.Two_permits_in_one_month_give_two_parts_and_their_sum`, `…A_change_of_the_history_marks_the_month` | +2 / +2 (history, parts) |
| 7 | Header of the own document: `header.X` (today refused, `headerNotAvailable`); an edit of the header marks its months | `HeaderReadTests.An_edit_of_the_header_marks_the_reader` | +1 / +1 |
| 8 | One list of sources + offset of the month + kind PI in the edges; rings; **migration** | `MonthOffsetTests.A_change_in_March_marks_April_and_not_March`, `…A_ring_in_the_same_month_is_refused`; the guard of H2 | reads of the graph: not more than today |
| 9 | "What this number read"; closed lists of names; **migration** | `NumberReadsTests.The_number_names_the_document_and_the_month_it_read`, `NameFromListTests.A_name_outside_the_list_gives_a_reason` | 1 insert in a set |
| 10 | `document(…)`, other months, all column types; key, `all`, state of the source; empty months | `OtherDocumentTests.Two_documents_for_one_key_give_a_reason`, `…An_unapproved_month_gives_a_reason_when_only_approved_counts`; price test 1 = 1,000 | target ≤ 6 per template and year, equal for both |
| 11 | `pi(…)` in document scripts; results of a methodology in another document | `PiResultSourceTests.A_new_run_of_the_stream_marks_the_reader` | target ≤ 2 per stream, equal for both |

1 to 4 are worth having alone. The catalogue (3) may go first: it needs nothing. **Migrations:** 8 widens `CK_FDep_Source`, which ties kind 6 to a template and leaves PI no kind, and adds the offset, so that 10 and 11 need none; `calc.MethodologyDependency` holds only two methodologies, so results in another document are stored as document edges, not there. 9 adds the table of reads. Memory: a registry is loaded whole as today; `document` and `pi` load only the named tables, columns and months.

**The switch (H7).** `Calculation:HiddenGivesReason`, **off** by default; notes are written in both positions. Off: the numbers of today. Turning on:
1. the list of rule-existing-scripts.md, and the comparison run of those methodologies (portion 1; `ScriptParityRunner` compares two versions, not two settings): methodology, document, row, old number, reason; it stores nothing;
2. the owner agrees; the switch is refused without a finished comparison;
3. the **open** months of the listed methodologies are queued; approved ones keep their numbers;
4. every run keeps the position in its record (in the JSON `calc.CalculationRun.ModulesProfileJson`, no migration), so a number can always be explained. Turning off queues the same months.

Test: `HiddenReasonSwitchTests.Turning_it_on_queues_open_months_and_leaves_approved_ones`.

**Way back.** 1, 2: the switch. 3, 4: remove; nothing stored. 5 to 7, 10, 11: an older program cannot read published scripts with the sentence; those versions are withdrawn first, a query for them goes with the portion. 8, 9: `Down` refuses while edges of the new kind or with an offset exist; the table of reads is dropped, it only explains.

**Not proven:** price of 10 and 11, and of the marks in 5 and 8; that every reader of `cfg.FormulaDependency` bears a second kind of source document; how often variants really lack components.
