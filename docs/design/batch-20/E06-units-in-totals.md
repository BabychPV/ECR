# E06. Different units in one total

For a decision by the owner. Read from the code at `868705884`; nothing was built, run or counted.
"Known" = read in the code. "Assumed" or "suspected" = not proven. All examples are invented.

## The decision

**When the rows of one column have different units, should the table show one total per unit instead of a single number (option B), or keep the single number with a visible warning (option A)?**
Default: **B**, with A done first as a quick step.

## The problem in one example

| Material | Amount | Unit |
|---|---|---|
| Material 1 | 12.5 | t |
| Material 2 | 3 400 | kg |
| **Total** | **3 412.5** | ? |

The true total is 15.9 t. The number 3 412.5 looks normal and means nothing.

## What happens today (known, unless marked)

| Place | Different units found? | What a person sees |
|---|---|---|
| Formula in a template or method | Yes, when it is published, if the units are set on the columns | Publication is refused until the formula converts the units |
| Formula over a column **without** a unit | No | Nothing |
| Formula over an amount whose unit is in the **next column** of each row | Suspected: no. A rule exists, but it looks only at the unit column itself, not at the amount beside it | Nothing |
| **Total row of a table** | No | The sum. Only on mouse-over, for a column without a unit: "the rows may have different ones" |
| **Sum of selected cells** (status bar) | No, even across columns in different units | The sum, no hint |
| **Total carried from one table to another** | No, only the kind of data is compared | The sum, no hint |
| Year page of calculation results | Yes | Each unit on its own line; a dash with an explanation where a year total has no meaning |
| Data collected from the source | Yes | Not added up; a message says why |

So the checks are strict in formulas and in collected data, and missing in the totals a person looks at most.

## The choices

| | What changes for a person | Price | Risk |
|---|---|---|---|
| **A. Warn only** | The sum stays, with a visible sign "units may differ" next to it, not only on mouse-over | Small: screens only | The wrong number is still there and can be copied. The sign also appears on columns where all rows do have one unit |
| **B. One total per unit** (default) | The template says which column holds the unit of the amount. The total becomes "12.5 t; 3 400 kg". One number appears only when all rows have the same unit | Medium: one new template setting (a table change), the total row on screen and on the server, publication checks, a one-time setting in existing templates | Low: stored values and calculated results do not change |
| **C. Refuse everywhere** | No total at all for a column without one unit; such a template cannot be published | Small to build, large to live with | Existing templates may stop publishing; people lose totals that are correct today |

## What B means in practice

**Shown**
- All rows in one unit: one total with its unit.
- Several units: one total per unit, never added together.
- Rows with a number but no unit: a separate part, "no unit: 2 rows".
- A column with no unit and no unit column named: the sum stays, with the visible sign from A.
- Selected cells: one sum per unit.

**Refused, only when a new template version is published**
- A formula that adds up an amount with units per row, without converting.
- A total carried into a column with a different unit.

The message says which column, why, and what to do: add a conversion or set the unit.

**Not touched**
- Template versions already published keep working.
- Approved months keep their numbers. The total row is not stored; it is added up when the table is opened, so older months will also show the new form.
- Nothing is converted silently. This is an existing rule of the project.

**Order of work.** Step 1 (no table change): the visible sign, the sum of selected cells per unit, and a warning for totals carried between tables. Step 2: the template setting and totals per unit; it needs its turn for a table change.

## Open questions for the owner

1. **Kilograms and tonnes:** both are mass, so the system could convert them and show "15.9 t". Default: show them separately. If wanted, a template can name the unit for the total, and the conversion is then stated on screen.
2. **Totals carried between tables in different units:** refuse at publication, or only warn? Default: warn first, refuse after existing templates have been checked.
3. **Who sets the unit column in existing templates?** Default: the system proposes it where a table has exactly one unit column, and a template administrator confirms.

---

## Technical annex

| Fact | Where (`src/`) |
|---|---|
| Add or subtract in different units refused | `Ecr.Expressions/Binding/UnitChecker.cs:111` |
| Compare refused | same, `:173` |
| Aggregates over different units refused | same, `:226` |
| Aggregate over a per-row unit refused | same, `:212`, through `IsRowScopedUnit` `:476` |
| Different dimensions refused | same, `:515` |
| A missing unit counts as compatible | same, `Same()`, about `:485-525` |
| Called at publication; error `ECR-TMPL-4223` | `Ecr.Application/Templates/PublishChecks.cs:429`; `Ecr.Application/Calculations/MethodologyUnitChecks.cs:110` |
| Per-row unit is true only if the referenced column itself is of type Unit | `Ecr.Application/Templates/SnapshotUnitContext.cs:60-63` |
| Total row in the browser and for long tables on the server: no units | `Ecr.Web/src/features/grid/gridTotals.ts`; `Ecr.Infrastructure/Persistence/TableTotalsReader.cs` |
| Mouse-over hint `grid.totalsNoUnitHint` | `Ecr.Web/src/features/grid/DocumentGrid.tsx:4837` |
| Status bar sums: no units | `Ecr.Web/src/features/grid/selectionStats.ts:63`; `statusSums.tsx:78` |
| Rollup and check relations: types only | `Ecr.Application/Templates/RelationSpecValidator.cs:60-90`; `Ecr.Application/Calculations/RollupEvaluator.cs:82` |
| Good example, year page | `Ecr.Application/Documents/CalculationYear/CalculationYearViewBuilder.cs:39`; `Ecr.Web/src/features/calcResults/CalcResultsGrid.tsx:241` |
| Collected points in mixed units not folded | `Ecr.Infrastructure/Jobs/CollectedFold.cs:130` |

**Suspicion, not proven.** `SUM([Amount])` beside a unit column `[AmountUnit]` passes publication: the reference is to a decimal column, so `SnapshotUnitContext` answers "no per-row unit". The checker's own tests pass only because their stand-in context marks `Amount` by hand (`tests/Ecr.Expressions.Tests/Binding/UnitCheckerTests.cs:141`). First step: a failing test with the real context.

**Table change for B, in words.** The column definition gets one optional reference, "unit is in column", to a column of type Unit in the same table. It is copied with a new template version and is empty for existing columns. The setting is what makes `IsRowScopedUnit` answer correctly. The server total groups by the unit of the row in the same single query.

**Assumed, to check first:** how many columns with totals have no unit; how many tables keep the unit as plain text or inside the row name. The system cannot recognise those; they need a real unit column.
