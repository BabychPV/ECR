<!-- audience: all -->
# 7. Reference screens of the “Configure” group (read-only)

In the “Configure” group you see templates, registries, permits, methodologies, expressions and units. For an ordinary user they are open for viewing only: there are no create or edit buttons. An administrator sees the same screens with extra buttons (sections A2 and A3).

All screens are built the same way: a heading and one sentence about what the screen is, a row of indicators, filters and a table.

## 7.1. Templates

![Templates: a list with versions and state](img/user/admin_templates.webp)

A template is the structure of a report: sheets, tables, columns, formulas and rules. Documents are created from a published version and stay on it.

- Indicators: the number of templates, published versions, drafts in progress, and documents that use them.
- Filters: “Search” (name or code) and “State”.
- Columns: “Template”, “Current version”, “Draft”, “Documents”, “Updated”, “State” (“Published” or “Archived”).

## 7.2. Registries

![Registries: a list of registries, the number of entries and fields](img/user/admin_registries.webp)

Registries are needed so that cells, formulas and mappings take values from them: sources, substances, fuel, limits.

- Indicators: the number of registries, entries, entries changed this month, and registries with a validity period.
- “Search” — by name or code.
- Columns: “Registry”, “Entries”, “Fields”, “Entries changed”, “Properties”.

A document cell stores a reference to a registry entry, not text. If an entry is renamed, the new name is visible in all documents. If an entry stops being valid in a period, the document row loses its link, and the sheet cannot be submitted until you choose a valid entry.

## 7.3. Permits

![Permits: tabs, indicators, a list of permits with dates and state](img/user/admin_permits.webp)

These are environmental permits with limits, volumes and accumulation sites. Sheets read the permit directly, so you do not need to enter the limits again.

- Tabs: “Permits”, “Lists”, “Groups”, “NAE structure”.
- Indicators: the total number of permits, how many are valid, how many end within the next 120 days, and how many are not read by any sheet.
- Filters: “Search permits” (number or name), “Types”, “States”.
- Columns: “Permit” (number and description), “Type”, “Valid” (under the date — “Ends in N days”), “Rows”, “Used in documents”, “State” (“Valid” or “Expired”).

## 7.4. Methodologies

![Methodologies: a list of calculation methodologies with versions](img/user/admin_methodologies.webp)

Methodologies describe how emissions are calculated: formulas, constants and the rules that link them to table rows. Documents are calculated by the published version of a methodology.

- “Search methodologies” — by code or name.
- For each methodology the code is shown, the version (for example, “V3”) and the calculation mode (“Previous arithmetic · trace: errors only”), the number of earlier versions, and the buttons “Open script editor”, “Versions” and “Simulate”.

## 7.5. Expressions

![The expression editor: dialect, template and template version](img/user/admin_expressions.webp)

This is the expression editor, where you can check the syntax of a formula. At the top you choose the “Dialect” (for example, “Template formula”), the “Template” and the “Template version” (“Syntax only”). Below there is an empty field for the expression and a hint: “Enter an expression. It is checked exactly as when publishing”.

## 7.6. Units

![Units: units by dimension, the base unit and the factor](img/user/admin_units.webp)

Units are grouped by dimension. Each unit converts to the base unit of its dimension, so values from different sources can be compared.

- Indicators: the number of units, dimensions, and units with an offset (temperature).
- Filters: “Search” and “Dimension”.
- Columns: “Unit”, “Dimension”, “Base unit”, “Factor to base”, “Offset to base”.
- The “Check a conversion” button lets you check a conversion between units.

Remember: in a document table, units are not converted automatically. Enter the value in the unit given in the column heading.

## Frequently asked questions

- **Why can’t I change a registry entry?** Editing is available only to the administrator. If a registry is synchronized from an external system, it is not edited by hand.
- **Where can I change a template?** Templates are edited by the administrator (section A2).
