<!-- audience: admin -->
# A3. Registries, permits, methodologies, expressions, units, gas composition

This section describes how the administrator edits reference data. An ordinary user sees these screens read-only (section 7). The administrator has create and edit buttons on them.

The sub-screens of a registry (entries, designer, the “master — subordinate” editor, “Registry impact”), the permit card, methodology versions and scripts are described in section A8.

## A3.1. Registries

![Registries for the administrator: the “Switch master source” and “New registry” buttons, the “Used in” and “State” columns](img/admin/admin_registries.webp)

The buttons: “Switch master source” and “New registry”. Extra columns compared with the user view: “Used in” (how many template columns refer to the registry) and “State” (“Published”). In the indicators, instead of the number of registries with a validity period, there is the number of template columns that use registries.

Selecting a row opens the registry side panel: the number of entries, the fields, where the registry is used, when entries were changed, the properties and the master source. The panel buttons: “Registry designer”, “Entries and validity”, “Open data”.

What you need to know:

- Entries are edited by someone who has the right to edit registry data. The structure (the designer) is changed by someone who has the right to change structure. Publishing needs a third right.
- A registry synchronized with AF is not edited by hand: the entries come from AF.
- An entry has a change history (“was → becomes”) and also the “Values as of” field.
- The “Affected documents” tab shows documents of open periods whose calculations depend on the registry. Recalculation for them is started by someone who has the recalculation right.
- Registries can be exported to CSV (which can be uploaded back) or to Excel for a chosen date.
- You cannot change a registry that is referred to by a field of another registry, template formulas or methodology versions while they read it. First change or disable them.
- An unused registry can be archived and permanently deleted: this needs a separate right and entering the registry code with a reason. The system has a separate built-in role for this (see section A5); check how it is named on your screen on the “Roles” tab.

## A3.2. Permits

![Permits for the administrator: the “Permit types” tab, the “New permit” button and the “Actions” column are added](img/admin/admin_permits.webp)

Tabs: “Permits”, “Permit types”, “Lists”, “Groups”, “NAE structure”. The “New permit” button. The table has an extra “Actions” column with a “…” menu.

The screen shows the same indicators and filters as for the user (section 7.3).

## A3.3. Methodologies

![Methodologies for the administrator: the “New methodology” button, a list of methodologies with versions](img/admin/admin_methodologies.webp)

The “New methodology” button. For each methodology: “Open script editor”, “Versions”, “Simulate”, the version number and the calculation mode.

What you need to know:

- Constants, formulas and rules of methodologies can be edited by those who were given the matching rights. Publishing a methodology version is done by a separate “dangerous” right.
- The author of a methodology version publishes it themselves if they have the publishing right: there is no “four eyes” rule.
- If a methodology formula reads a field of an entry that comes from a registry column, first bind the methodology to a table with such a column, and only then run the golden test and publish. Otherwise the test and the simulation give an error, and publishing is refused.
- Evaluating a formula has limits: 20,000 steps and 96 levels of nesting. If a formula goes over the limit, the system suggests splitting it into several calculated columns.

## A3.4. Expressions

![The expression editor](img/admin/admin_expressions.webp)

The expression editor checks the syntax of a formula the same way as when a template is published. Column formulas can be edited by those who have the right to edit formulas. The designer does not accept formulas of the “cell” scope: only a column or a row.

## A3.5. Units

![Units for the administrator: the “Check a conversion” and “New unit” buttons, the “Used in” column](img/admin/admin_units.webp)

The buttons: “Check a conversion” and “New unit”. An extra indicator: “not used anywhere” (44 in the example). The extra “Used in” column shows how many template columns and registry fields refer to the unit. A new unit is added by someone who has the right to the unit catalog.

## A3.6. Gas composition

![Gas composition: streams, cases and composition versions, sum check](img/admin/admin_gas-composition.webp)

Streams, their calculation cases and versions of the gas composition. The calculation takes the version that is valid in its period.

- The “New stream” button.
- Indicators: the number of streams (523 in the example), streams with a sum that is not 100 %, with a sum below 90 %, and without a composition.
- Filters: “Search” (name, number or Id), “Location”, “Gas type”.
- Columns: “Number”, “Name” (with the location and gas type under it), “Cases”, “Versions”, “Latest version from”, “Σ check” (“OK” or the warning “NOT 100 %”).


## Frequently asked questions

- **I see a button, but it does not work.** Most likely you do not have the right. Rights are given on the “Security” screen (section A5).
- **I cannot change a registry.** It may be synchronized from AF, or formulas refer to it.

Step by step: [A11. How to: registries, permits, methodologies, expressions, units, gas composition](a11-kak-spravochniki.md)
