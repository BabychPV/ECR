# F400: a script can ask for anything the system has

**What is missing today** (read in code, touches-f400.md): other documents only through DOCVALUE (one kind of template, the month calculated); permits and gas only if one knows the registry codes behind them; a hidden permit gives 0 without a word; the editor suggests none of it.

## The language: one sentence for every source

The declaration `table Alias = [Template.]Table;` and the aggregates stay. They get a wider right side; nothing else is new to learn:

```ecr
rows from FUEL;
source Limits = permit("AIR_PERMIT").table("LIMITS") of row.Permit;
source Gas    = gas.components of row.Stream, variant row.Variant;
source Water  = document("WATER_YEAR").table("INTAKE") month period.Month - 1;
source Flare  = pi("FLARE_EVENTS");
source Boiler = registry("BOILER");

var limit = Sum(Limits.Value where Limits.Substance == "NOx");
var h2s   = IfAbsent(Sum(Gas.MolPercent where Gas.Component == "H2S"), 0);
```

`document` means a document **of the same project** (rule AC-10 of DOCVALUE). `gas` goes by role, not by code. DOCVALUE, STREAMVALUE and REG… stay for good.

## No silent zeros

| What happened | Today | Then |
|---|---|---|
| The permit, variant or document asked for exists but is hidden: draft, ended, not yet in force | 0 | no value; the row says "Permit N-1 ended on 14.06, the month ends on 30.06. Extend the permit, or choose the one in force" |
| Nothing is chosen in the row | 0 | no value; "no permit chosen in column Permit" |
| The owner is visible, no row fits (component not in the composition) | 0 | **stays 0**, with a note "H2S is not in variant Summer, counted as 0" |
| The document has no such table | 0 | no value, with the reason (portion 2) |
| The author wrote `IfAbsent(x, 0)` | does not exist | 0, wanted. It catches only "not there", never an error in the data |

The way is there: `#N/A` with `RegistryMiss` already travels to the page. It gets a cause (draft / ended / not yet / not chosen / no table). Hidden entries are already in memory when the snapshot is built, so a cause costs no command. If a condition is of a kind where hidden and absent cannot be told apart, the 0 stays and the note says so. Notes: one line per table and cause with a count, like `CompositionSum`, not one per row. Only methodologies change; cell formulas use the same class (`RegistryForms`) and must be held by a test.

## Dependencies: found and watched

- **Names of sets are known at publication**: template, table, permit type, registry, stream are literals. Each writes its use (`cfg.RegistryUse`, `cfg.FormulaDependency`), as now; the graph refuses a cycle and orders the calculation.
- **What cannot be known before the run:** *which* entry, row or month is asked, when that is computed (`of row.Permit`, `REGFIND(…, key)`), and which member of a list a computed name picks. No text can tell this; it depends on the data.
- **How it is watched then:** by the whole set, never less. A change of any entry of the registry recalculates its readers of that month or year (`ScriptRegistryScopes`: not proven = all months). This recalculates too much, never too little. The run also writes down what it really read, only to explain a number, never to skip a recalculation.
- **A computed name of a set** needs its closed list: `document(row.Kind) one of ("WATER_YEAR", "FUEL_YEAR")`. All of the list are loaded and watched. A name outside it: a reason in the row. Without a list: publication refuses and says to add one (today every computed registry code is refused).

## Portions (each at most 800 lines, own way back)

| # | What | Red test first | Price: commands for 1 / 1,000 rows |
|---|---|---|---|
| 1 | Hidden or not chosen owner → reason in REG… of methodologies; `IfAbsent`; texts; comparison run | `HiddenOwnerReasonTests.A_permit_that_ended_in_the_month_gives_a_reason_not_zero`; guard: `Cell_formulas_keep_their_answers` | +0 / +0 (snapshot: 5 / 5, read in code) |
| 2 | The same for `Sum/Count/Any` over a table the document lacks; notes for the zeros that stay | `TableAbsentReasonTests.A_sum_over_a_table_the_document_does_not_have_is_no_zero` | +0 / +0; notes 1 insert in a set |
| 3 | Catalogue (catalogue.md) | `SystemCatalogueTests…` | ≤ 6 for 1 or 50 addresses |
| 4 | Suggestions and hover in the editor (critique.md) | web: `offers the tables of a permit after permit("…").` | 1 request, cached |
| 5 | `source … permit`, `registry`, `gas`: parser, binder, uses; over the same snapshot | `SourceDeclarationTests.A_permit_table_needs_no_registry_code` | +0 / +0 |
| 6 | `document(…)`, other months, all column types; uses, graph, cycles, submit gate | `OtherDocumentTests.A_change_of_the_other_document_recalculates_the_reader`, and the price test 1 = 1,000 | target ≤ 6 per template and year, equal for both |
| 7 | `pi(…)` and results of a methodology in another document | `PiResultSourceTests.A_new_run_of_the_stream_recalculates_the_reader` | target ≤ 2 per stream, equal for both |
| 8 | Closed lists of names; "what this number read" | `NameFromListTests.A_name_outside_the_list_gives_a_reason` | ≤ the sum of the list; reads: 1 insert in a set |

Order: 1, 2, 3, 4, then 5 to 8. 1 and 2 are worth having alone. 8's record of reads needs a table, so a migration token; the others need none (to check for 6: `FormulaDependency` has the fields, its unique index not looked at). Memory: a registry is loaded whole as today; `document` and `pi` load only the named tables, columns and months.

**Way back.** 1 and 2: setting `Calculation:HiddenGivesReason` (off = numbers of today), no data to turn back; numbers written meanwhile are recalculated. 3, 4: remove; nothing stored. 5 to 8: published scripts that use the sentence cannot be read by an older program: before going back those versions must be withdrawn, and a query for them goes with the portion.

**Before 1 is switched on:** the list of rule-existing-scripts.md to the owner; then a run of those methodologies with the switch on beside the stored numbers (the comparison of `ScriptParityRunner` is built for two versions, a comparison of two settings is part of portion 1): the owner sees methodology, document, row, old number, reason. Approved months are not touched.

**Not proven:** price of 6 and 7; that every reader of `cfg.FormulaDependency` bears a second kind of source document; how often variants really lack components.
