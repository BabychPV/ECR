# Enable-OwnerAccess

Turns on the document owner mode of a project through the product API only (no SQL). Default is preview; `-Apply` needs
`-ConfirmProject <code>`. Every step is idempotent: a repeat prints `already`.

Input (UTF-8 CSV in `-InputDir`, a missing file means "nothing to do"; lists are separated by `;`):

| File | Columns |
|---|---|
| `users.csv` | `UserName, DisplayName, Email, Roles` (existing role codes; roles with dangerous permissions are refused) |
| `limits.csv` | `TemplateCode, MaxDocuments` (empty = no limit), e.g. `HSE401,3` and `HSE400,1` |
| `owners.csv` | `DocumentId, OwnerUserName` (the new owner needs a role with Write on the project) |
| `handoffs.csv` | `DocumentId, SheetCode, TableCode, MonthNumber, PeriodKey, Performers, Exclusive, Note` (performers by display name) |

Order:

1. `-Phase Prepare` (administrator): users → roles → limits → owners. New passwords go to `-OutFile` (absolute path outside git),
   never to the screen; the product asks to change them at first sign-in. Restrict access to that file yourself.
2. `-Phase Mode` (administrator with `Project.Manage`, grant Manage and `Security.ManageRoles`): exit code 2 lists what blocks
   the switch (submitted sheets, parts sent to the owner, assignments not issued by the owner). `-Mode Legacy` is the rollback.
3. `-Phase Handoffs`, once per owner, signed in as that owner: in owner mode only the owner issues assignments; an assignment
   issued by anybody else stops working after the switch and blocks it.
4. `-Phase Verify` (administrator, read only): matrix user × document; exit code 3 when a row differs from the files.

The matrix is computed from the owner, the assignments and the effective access of each person. It is not a sign-in as that
person: the sign-in of every persona is a separate check in the window.
