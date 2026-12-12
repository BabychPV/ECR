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
   never to the screen; the product asks to change them at first sign-in. Before the first password is written the tool
   limits access to the file to the current user, Administrators and SYSTEM (protected ACL, no inheritance from the folder;
   mode 600 outside Windows) and stops if it cannot (OPS-8, audit 2026-12). Delete the file once the owners have their own
   passwords: whoever ran the tool knew the one-time ones.
2. `-Phase Mode` (administrator with `Project.Manage`, grant Manage and `Security.ManageRoles`): exit code 2 lists what blocks
   the switch (submitted sheets, parts sent to the owner, assignments not issued by the owner). `-Mode Legacy` is the rollback.
3. `-Phase Handoffs` (administrator): the administrator may issue assignments on any document. Optional variant with
   `-OutFile <the file of Prepare>`: signs in as each owner of `owners.csv` instead. At the first sign-in the one-time
   password is changed through the product API and the new one is added to the same file (the last line of a user is the valid
   one). The person still has to set an own password afterwards: the file is known to whoever ran the tool. An owner without a
   line in the file (existing account) is skipped; run the phase with `-Credential` of that owner and no `-OutFile`, or let the
   owner do it in the product. Preview changes no password.
4. `-Phase Verify` (administrator, read only): matrix user × document; exit code 3 when a row differs from the files.

The matrix is computed from the owner, the assignments and the effective access of each person. It is not a sign-in as that
person: the sign-in of every persona is a separate check in the window.
