<!-- audience: admin -->
# A16. How to: cards and links between documents

Step-by-step recipes for the cards of a project, a template, a registry, a permit and a methodology, and for setting up links between documents. The cards are described in section [A8](a08-detali-i-svyazi.md).

## A16.1. How to change a template card

Goal: change the business key, the document limit and the rule for annual data of a template.

**Who can:** the “Template administrator” role.

1. Open “Templates” and click the template name.
2. In the card, check the blocks “Code” (the business key; it does not change after saving), “Dependent objects” and “Documents per project”.
3. Change the field you need and save.

![The template card: “Code”, “Dependent objects”, “Documents per project”, “Editing annual data”](img/admin-howto/a10-template-card.webp)

**Result:** the card is saved. The limit and the rule for annual data apply to new documents.

**If it does not work:**
- Fields are read-only. The version is published; the template card can be changed only within the permissions of the role.
- The code does not change. The business key is fixed after creation: projects refer to it.

## A16.2. How to change a registry card

Goal: change the fields, relations and rules of a registry without losing its history.

**Who can:** a role with the permission to manage registries.

1. Open the registry and click “Registry designer”.
2. Check the sections “Fields”, “Relations”, “Rules”, “History” and “Where used”.
3. Make the change and click “Save draft” or “Save and publish” (A11.3).

![The registry designer with the sections of the card and the save buttons](img/admin-howto/a11-registry-constructor.webp)

**Result:** the card is saved. The “History” section records the change.

**If it does not work:**
- Publishing fails. Check the relations and rules: the error names the field.

## A16.3. How to change a permit card

Goal: correct the dates, parameters and sources of a permit.

**Who can:** a role with the permission to manage permits.

1. Open “Permits” and click the permit number.
2. On the “Overview” tab, correct the dates “Issued”, “Valid from” and “Valid to”.
3. On the “Sources & parameters” tab, check the parameters.
4. On the “Used in” tab, see the documents that refer to the permit.
5. Click “Save changes” or “Discard changes”.

![The permit card: the tabs “Overview”, “Sources & parameters”, “Used in” and the save buttons](img/admin-howto/a11-permit-card.webp)

**Result:** the card is saved. Documents that refer to the permit see the new dates.

**If it does not work:**
- Saving fails. Check the required dates “Valid from” and “Valid to”.

## A16.4. How to change a methodology card

Goal: change the versions, calculation modes and bindings of a methodology.

**Who can:** a role with the permission to view and change methodologies.

1. Open “Methodologies” and click “Versions” in the methodology’s row.
2. Choose a version and change the modes: “Arithmetic”, “Calendar convention”, “Trace level”. Click “Save modes”.
3. In the bindings block below the modes, check which documents and columns the methodology is bound to.

![The methodology versions: the calculation modes and the bindings block](img/admin-howto/a11-methodology-versions.webp)

**Result:** the modes are saved. A change of mode changes the calculation, so it is part of the comparison when the version is published.

**If it does not work:**
- The mode does not save. Check that the version is a draft, not a published version.
- The binding is not visible. Refresh the page and check that the methodology is bound to the right document.

## A16.5. How to set up links between the tables of a template

Goal: set which table takes its numbers from another table within one template.

**Who can:** the “Template administrator” role.

1. Open the template version and choose “Table relations” in the “More ▾” menu.
2. If the version is published, clone it to a draft (A10.5). Relations in a published version cannot be changed.
3. Add a relation if a table must take numbers from another table. Otherwise leave the table without relations: this is a valid structure.
4. Publish the version when the relations are ready.

![The “Table relations” screen with the note that relations in a published version cannot be changed](img/admin-howto/a10-version-relations.webp)

**Result:** the relations are visible in the version. A table with a relation takes values from the related table.

**If it does not work:**
- A relation does not give the value you expect. Check that the related table is filled in the same document.
- The relation does not save. The version is published: clone it.
