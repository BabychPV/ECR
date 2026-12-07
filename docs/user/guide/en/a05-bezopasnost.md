<!-- audience: admin -->
# A5. Security: roles, access, users

This section describes how the administrator gives out rights: through roles, access to projects and sheets, and user accounts.

![Security: the tabs “Roles”, “Grants”, “Users”, “Session”, the list of roles and the rights of the selected role by group](img/admin/admin_security.webp)

## A5.1. How it works

A role is a set of rights. Built-in roles cannot be changed, and dangerous rights are marked with a shield. Menu items and buttons depend on the role. Besides the role, there is an access level to a project or sheet: “none”, “read”, “write”, “submit”, “approve”, “manage” (each next one includes the previous ones). It decides what a person can do with this particular sheet. A role without access to a project shows nothing.

## A5.2. What is on the screen

1. At the top right — the “New role” button.
2. Tabs: “Roles”, “Grants”, “Users”, “Session”.
3. The “Roles” tab has two modes: “One role” and “Compare roles”.
4. On the left — the list of roles. Each has a name, a code and a label “built-in” or “custom”. A shield with a number shows how many dangerous rights the role has.
5. On the right — the rights of the selected role by group (“Calculations”, “Documents” and so on) with the total “Granted N of M”. Dangerous rights are marked with the label “Dangerous”.
6. For a built-in role, the banner “Built-in role — read-only” is shown. To get a different set of rights, select “Clone as custom role” or create a new role.

The set of rights of an existing role cannot be edited. If you need something different, create a new role and assign it.

## A5.3. Built-in roles

The system has these built-in roles (the names on the screen may differ):

- “System administrator” — all safe rights and ten dangerous management rights. It does not have authorship of state forms, reopening of periods and changing the document key: only a new role created specially gives these.
- “Template administrator” — working with templates and viewing registries.
- “Period administrator” — the calendar of periods and projects.
- “Data entry” — creating, importing, exporting and submitting documents.
- “Approver” (“Approver”) — viewing, export, returning for rework, report slices.
- “Auditor” — viewing everything and the audit log.
- “Document owner’s deputy” and “Document supervisor” — replacing the owner while they are away.
- “Initial setup administrator” — only managing users and roles.
- Separate roles for viewing regulatory reports and for deleting registries.

## A5.4. Users and operations

- Accounts are domain accounts (Windows, the password is not stored in ECR) or local accounts (a name and a password).
- For a user you can: assign roles (with a start and end of validity and a scope), set an email address, turn on “Alerts” (a summary of failures), reset the password, block and unblock.
- You cannot block yourself or reset your own password. You cannot leave the system without the last administrator.
- After a password reset, the person must change it when signing in.
- Roles can also be assigned to domain groups. A role with dangerous rights for a group needs confirmation.
- You can view the system “as another user” (a special right is needed): a mode label appears at the top.

Password rules for local accounts: the minimum length is 12 characters by default; passwords that are too simple and passwords that contain the sign-in name are forbidden; the new password must differ from the current one. After several failed attempts (5 by default), the account is blocked for 15 minutes.

Which domains and AD groups match which roles is decided by the customer.

## A5.5. The owner’s deputy

If the owner is away (illness, vacation) and the project works in owner mode, give another person the deputy role for the project and for a period of time. A deputy can fill in and submit documents instead of the owner, but does not transfer or receive ownership and does not create or delete documents. The role can be narrowed to individual sheets and months.

## A5.6. The “Session” tab

![The “Session” tab: sign-out after inactivity and retention periods](img/admin/security-session.webp)

The tab answers the question of how long a signed-in user can be inactive and how long logs and audit are kept.

1. “Sign out after N min without activity” — after how many minutes without actions the system ends the session. From 5 to 480 minutes is allowed, 30 by default. Only human actions count (clicks, keys, scrolling); background polling does not extend the session. A warning appears a minute before sign-out. The new value applies to all open sessions without a restart.
2. “Technical logs retention” — from 30 to 36500 days, 400 by default. Shortening the period irreversibly deletes older entries at the next cleanup.
3. “Minimum audit depth” — from 120 to 1200 months, 120 by default. Audit entries (including successful sign-ins, failed attempts and blocks) are kept for at least this time. You cannot set less than 120 months.
4. The “Save” button is active when the values are changed and valid.

The screen also has the tabs “Grants” and “Users” (sections A5.2 and A5.4).

![The “Grants” tab](img/admin/security-grants.webp)

![The “Users” tab](img/admin/security-users.webp)

## Frequently asked questions

- **The role is there, but the project is empty.** A role without access to a project shows nothing. Give access.
- **I cannot remove a right from a built-in role.** Create a new role.
- **What is “Session”?** The tab for session settings and retention periods (section A5.6).

Step by step: [A13. How to: security, roles and users](a13-kak-bezopasnost.md)
