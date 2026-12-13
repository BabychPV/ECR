<!-- audience: admin -->
# A10. How to: templates

Step-by-step recipes for working with templates: creating, importing, versions, structure and table relations. The screens are described in section [A2](a02-shablony.md); here are only the actions.

## A10.1. How to create a template

Goal: create a new report template with a business key that projects will refer to.

**Who can:** the “Template administrator” or “System administrator” role.

1. In the menu, open the “Configure” group and the “Templates” item.
2. Click “New template”.
3. In the dialog, fill in:
   - “Code” — the business key. Projects refer to it, so it cannot be changed after saving.
   - “Name · English”, “Name · Русский”, “Name · Қазақша”. The name is shown to operators; a language left blank falls back to the default language.
4. Click “Save”.

![The “New template” dialog with the fields “Code”, “Name · English”, “Name · Русский” and “Name · Қазақша”](img/admin-howto/a10-template-new-dialog.webp)

**Result:** the template appears in the “Templates” list with the “Draft” column. You fill in the structure (sheets, tables, columns) in a version that you open from the template card (A10.3).

**If it does not work:**
- The “Code” field does not allow saving. Use Latin letters, digits and underscores.
- A template with this code already exists. Template codes are unique.
- There is no “New template” button. Your role has no permission to manage templates.

## A10.2. How to import a template from a file

Goal: load a ready template package (`.ecr-template.json`), for example from another environment.

**Who can:** the “Template administrator” role.

1. Open “Templates”.
2. Click “Import template”.
3. At step 1, “Package file”, choose a `.ecr-template.json` file up to 8 MB in size. The file is sent only to the import check.
4. Follow the next steps of the dialog and confirm the import with the dialog buttons.

![The “Import template package” dialog, step 1: choosing a .ecr-template.json file](img/admin-howto/a10-template-import-dialog.webp)

**Result:** after you confirm the import, the template appears in the “Templates” list.

**If it does not work:**
- The file is not accepted. Check the extension (`.ecr-template.json`) and the size (up to 8 MB).
- The check reports structure errors. Fix the file at the source and import it again.

## A10.3. How to create a new template version

Goal: start changing the structure of a template without touching the published version that documents are already filled in.

**Who can:** the “Template administrator” role.

1. Open “Templates” and click the template name.
2. In the template card, click “New version”.
3. In the “Version number” field, enter a number in the Major.Minor.Patch.Build format. The number says what kind of change this is.
4. Click “Save”.

![The “New version” dialog with the “Version number” field in the Major.Minor.Patch.Build format](img/admin-howto/a10-version-new-dialog.webp)

**Result:** a new draft version is created. The published version does not change. Documents are created only from a published version and stay on it.

**If it does not work:**
- The version number is rejected. Use four parts separated by dots, for example `1.0.3.0`.
- A version with this number already exists. Choose a higher number.

## A10.4. How to view the structure of a version

Goal: see the sheets, tables and columns of a version in the order in which operators see them.

**Who can:** the “Template administrator” or “Viewer” role (view).

1. Open the template and click the version number in the “Versions” list.
2. Click “Show or hide the structure” to expand the tree of sheets and tables.
3. Check the counters “Columns”, “Rows”, “Formulas” and the “Preview” button.

![The template version: the structure tree, the counters “Columns”, “Rows”, “Formulas” and the “Column groups…” and “Preview” buttons](img/admin-howto/a10-version-structure.webp)

**Result:** the content of the version is visible. A column can be changed with “Edit” (name, type, unit). Its appearance is changed with “Appearance”, which is available after publishing.

**If it does not work:**
- The “Edit” and “Appearance” buttons are missing. The version is published and frozen. For structural changes, clone it (A10.5).
- The tree is empty. The version is not filled in yet: open the draft and add sheets and tables.

## A10.5. How to clone a published version to a draft

Goal: change the structure of a template while keeping the published version as it is.

**Who can:** the “Template administrator” role.

1. Open the published version of the template.
2. Click “Clone to new draft”.
3. Or open the “More ▾” menu and choose “Clone version”.

![The “More” menu of a published version: “Access matrix”, “Table relations”, “Clone version”, “Withdraw from use”](img/admin-howto/a10-version-more-menu.webp)

**Result:** a new draft with a copy of the structure appears. You can change it; after checking it, publish it. The published version stays unchanged.

**If it does not work:**
- The button does not respond. The version is already a draft. Open it directly from the list of versions.
- There is no “Clone version” item in the “More” menu. Your role has no permission to manage templates.

## A10.6. How to view and change table relations

Goal: set which table takes its numbers from another table.

**Who can:** the “Template administrator” role.

1. Open the template version and choose “Table relations” in the “More ▾” menu.
2. Look at the list of relations. Relations are optional: a table without relations is independent.
3. To change a relation in a published version, clone the version (A10.5). Direct changes are blocked, because a relation defines where numbers come from; changing it silently would change forms that have already been submitted.

![The “Table relations” screen of a published version with the note that a relation can be changed only in a cloned version](img/admin-howto/a10-version-relations.webp)

**Result:** the relations are visible. In a draft they can be added or changed.

**If it does not work:**
- A relation cannot be changed. The version is published; clone it.
- A table takes the wrong numbers. Check the relation in the draft and publish the corrected version.

## A10.7. How to retire a version from use

Goal: remove an outdated version from the list for new documents without touching the documents already created.

**Who can:** the “Template administrator” role.

1. Open the published version.
2. Open the “More ▾” menu and choose “Withdraw from use”.
3. Confirm the action if the system asks for it.

**Result:** the version is no longer offered for new documents. Documents already created on it stay on this version.

**If it does not work:**
- The item is missing from the menu. Your role has no permission to manage templates.
- The version is still offered in a project. Check the “Templates” tab of the project card (section [A9](a09-kak-proekty-i-kampaniya.md)).

## A10.8. How to set the number of documents of a template in a project

Goal: limit how many documents of this template can be created in one project (year).

**Who can:** the “Template administrator” role.

1. Open the template card.
2. In the “Dependent work” block, check how many projects and documents are linked to the version.
3. In the “Documents per project” field, enter the maximum (for example, “Not more than 1”).
4. In the “Default rule in a project” block, choose the rule a project gets when the template is attached to it: “Whole window: year data” or “As in the project”. Later the rule is changed per project on the “Templates” tab of the project.

![The template card: “Dependent work”, “Documents per project” and “Default rule in a project”](img/admin-howto/a10-template-card.webp)

**Result:** a project cannot have more documents of this template than the limit. Annual data is edited by the chosen rule.

**If it does not work:**
- The field does not save. Check that you are not in a published version, where the card is read-only.
- There are already more documents than the limit. The limit does not delete existing documents; it applies to new ones.
