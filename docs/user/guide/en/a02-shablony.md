<!-- audience: admin -->
# A2. Templates

This section describes how the administrator works with report templates.

The template card, the version editor and the “Table relations” screen are described in detail in sections A8.3 and A8.4.

![Templates (administrator view): the “Import template” and “New template” buttons, a list of templates with the number of documents](img/admin/admin_templates.webp)

## A2.1. What is on the screen

A template is the structure of a report: sheets, tables, columns, formulas and rules. Documents are created from a published version of the template and stay on it.

1. The buttons at the top right: “Import template” and “New template”.
2. Indicators: “templates”, “with a published version”, “drafts in progress”, “documents using them”.
3. Filters: “Search” (name or code) and “State”.
4. Columns: “Template” (name and code), “Current version”, “Draft”, “Documents”, “Updated”, “State” (“Published” or “Archived”).

Unlike a user, the administrator sees the number of documents created from each template.

## A2.2. What can be configured

Templates can be edited by someone who has the right to edit templates. Publishing a version needs a separate publishing right. Most often this is the template administrator or the system administrator.

In a template version (a draft) you can set up:

- The default column width. A whole number from 40 to 800 pixels is allowed. If the field is empty, the standard width of 140 applies. A width that a user set for themselves overrides the template one and changes nothing in the template.
- The order of columns and rows: by dragging the handle or with the “up/down” buttons. The order of columns can also be changed in a published version, the order of rows only in a draft.
- Conditional formatting: a rule is bound to a column, has a condition (greater than, less than, equal to, between, empty, and so on) and a style (fill color, text color, bold). Rules are applied in order, and the first one that fits is used. They can be changed only in a draft. Up to 500 rules per version. These colors are visible both in the table and in the export to Excel.
- Table relations: “sum from another table” (sum, average, minimum, maximum, count) and “reconciliation” (comparing two columns with a tolerance and a level: blocking, warning, information). A blocking reconciliation does not let you submit the sheet. In a published version, relations are frozen.

You cannot change a published version: clone it and edit the copy.

## A2.3. Moving to a new template version

A template version belongs to the whole project, so the whole project is moved. There is a trial-run mode: it shows a report but changes nothing. The move is refused if the project has submitted or approved sheets, if the project is archived, or if data would be lost in the move.

For very large projects, you must confirm that a backup exists before the move. A move can be rolled back only from a backup.

## A2.4. Importing the structure from Excel

The structure of a template (sheets, tables, columns) is imported from Excel by the administrator with a console utility, not by a user in the application. Details are in the installation guide and the utility documentation.

## Frequently asked questions

- **Why can’t I change a published version?** It is immutable. Clone it and edit the copy.
- **Column rights were lost when cloning.** The clone copies the bans and the “read”-level rights; higher rights must be granted again on the new version.

Step by step: [A10. How to: templates](a10-kak-shablony.md)
