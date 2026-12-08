<!-- audience: admin -->
# A13. How to: security, roles and users

Step-by-step recipes for the “Access” group: roles, grants, users, viewing as another user, the session timeout and log retention periods. The “Security” screen is described in section [A5](a05-bezopasnost.md).

## A13.1. How to create a role

Goal: create a role with a set of permissions, which is then assigned to people and grants.

**Who can:** the “System administrator” role.

1. Open “Security” in the “Access” group.
2. On the “Roles” tab, click “New role”.
3. Fill in “Code”. It is used in grants and in the audit. Codes of built-in roles cannot be changed; for a new role the code is set once.
4. Fill in “Name · English”, “Name · Русский” and “Name · Қазақша”.
5. In the “Permissions” block, tick what the role can do. Permissions are grouped by area, for example “Edit methodology formulas” (`Calculation.EditFormula`).
6. Give dangerous permissions (marked with a shield) only to people who need them.
7. Click “Save”.

![The “Roles” tab with the “New role” button and the list of built-in and custom roles](img/admin-howto/a13-roles.webp)

![The “New role” dialog with the “Code”, “Name” fields and the “Permissions” block](img/admin-howto/a13-role-new-dialog.webp)

**Result:** the role appears in the list. It does not see any project yet: access to projects, sheets and registries is granted separately (A13.2).

**If it does not work:**
- The code cannot be changed after saving. Check it before you click “Save”.
- The role is not visible in grants. Refresh the page; the list of roles is shared.

## A13.2. How to grant a role access to a project, sheets and registries

Goal: set where a role can work: in which projects, sheets, tables, columns and registries, and at what level.

**Who can:** the “System administrator” role.

1. Open “Security” and the “Grants” tab.
2. Choose a role in the “Role” field. Until a role is chosen, the screen shows the hint “Pick a role to see what it opens access to”.
3. Look at which projects, sheets, tables, columns and registries the role can reach, and at what level.
4. To add or change a grant, use the controls of this screen for the chosen role.

![The “Grants” tab: the “Role” field and the hint about choosing a role](img/admin-howto/a13-grants.webp)

**Result:** you see where the role can work. The role says what a person may do; the grant says where.

**If it does not work:**
- A user sees not all projects. Check the access of the role to the project on this tab.
- A user sees a menu item but cannot open it. Check the permissions of the role (A13.1).

## A13.3. How to create a user

Goal: create an account for a person or a service and assign roles to it.

**Who can:** the “System administrator” role.

1. Open “Security” and the “Users” tab.
2. Click “New user”.
3. In the “Type” field, choose:
   - “Domain account” — recognized by the domain SID. The name in the directory can change; access is kept.
   - “Local” — signs in with a password. Do not write the password into documents or e-mails.
4. Fill in “Login” or the “Domain SID”.
5. Fill in “Email”. Without it, notifications do not reach the person, and the alerts switch stays off.
6. In the “Roles” block, tick all roles of this person. These are the person’s permissions, so you see them in full.
7. Click “Save”.

![The “New user” dialog with the “Type”, “Login”, “Email” fields and the “Roles” block](img/admin-howto/a13-user-new-dialog.webp)

**Result:** the user appears in the “Users” list with the “Type”, “Access”, “Alerts” and “State” columns.

**If it does not work:**
- Alerts are off. Enter an email address: without it there is nowhere to send notifications.
- The user cannot sign in. Check the “State” column in the list and the account type.

## A13.4. How to block a user and reset a password

Goal: close access for a person who no longer works with the system, or help with a forgotten password.

**Who can:** the “System administrator” role.

1. Open “Security” and the “Users” tab.
2. Find the user in the list. The “State” column shows whether the account is inactive (“INACTIVE”) or is the initial account (“bootstrap”).
3. In the user’s row, click “Block” to close sign-in.
4. To reset the password of a local account, click “Reset password”.

![The “Users” tab: the columns “Login”, “Type”, “Access”, “Alerts”, “State”, “Last sign-in” and the actions “View as”, “Block”, “Reset password”](img/admin-howto/a13-users.webp)

**Result:** a blocked user cannot sign in. After a password reset, the person sets a new password.

**If it does not work:**
- There is no “Reset password” button. For a domain account the password is changed in the directory, not here.
- Alerts are not sent. Enter the user’s email address (A13.3).

## A13.5. How to see the system as a user does (view as)

Goal: check what a specific person sees and can do, without knowing their password.

**Who can:** the “System administrator” role.

1. Open “Security” and the “Users” tab.
2. In the user’s row, click “View as”.
3. Check the menu, projects and documents as the user sees them.
4. To return to your own work, sign out and sign in with your own account.

**Result:** you see what the user can access.

**If it does not work:**
- There is no “View as” button. Viewing as another user requires the corresponding permission.
- The user sees more or less than expected. Compare the roles (A13.3) and the grants (A13.2).

## A13.6. How to set the inactivity timeout

Goal: set after how many minutes without activity a person is signed out.

**Who can:** the “System administrator” role.

1. Open “Security” and the “Session” tab.
2. In the “Sign out after N min without activity” field, enter the minutes: from 5 to 480, default 30.
3. Save the value.

![The “Session” tab: the fields “Sign out after N min without activity” and the log retention period](img/admin-howto/a13-session.webp)

**Result:** the new value applies to all open sessions without a restart. Only a person’s actions count: clicks, keys and scrolling. Background polling does not extend the session. A warning appears one minute before sign-out.

**If it does not work:**
- The value is not accepted. The allowed range is 5 to 480 minutes.
- A user was signed out earlier than expected. Check whether the value was changed in the meantime.

## A13.7. How to set log retention periods

Goal: set how long technical logs and the audit are kept.

**Who can:** the “System administrator” role.

1. Open “Security” and the “Session” tab.
2. In the “Data retention” block, enter the “Technical log retention” in days: from 30 to 36500, default 400.
3. Save the value.

**Result:** technical logs older than the period may be deleted automatically by background cleanup. The new value applies at the next cleanup.

**If it does not work:**
- Old records have disappeared. Shortening the retention period permanently deletes older records at the next cleanup. Before shortening it, check the requirements of your regulations and audit.
- The value is not accepted. The allowed range is 30 to 36500 days.

## A13.8. How to assign a document owner deputy

Goal: give a person the right to work with documents in place of their owner.

**Who can:** the “System administrator” role.

1. Open “Security” and the “Roles” tab. The built-in role “Document owner deputy” (code `DocumentDeputy`) is already in the list.
2. Open the “Users” tab and choose the person.
3. In the “Roles” block, tick “Document owner deputy”.
4. Save the user.
5. On the “Grants” tab, check which projects and sheets the role can reach.

**Result:** the deputy sees and can work on the owner’s documents within the access of the role.

**If it does not work:**
- The deputy cannot see a document. Check the access of the role to the project on the “Grants” tab (A13.2).
