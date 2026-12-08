<!-- audience: admin -->
# A7. Notifications and interface texts

This section describes how the administrator sets up email sending and the interface texts.

## A7.1. Notifications

![Notifications: channels, rules and deliveries (some blocks in the screenshot were still loading)](img/admin/admin_notifications.webp)

The screen is for someone who has the right to manage notifications (a dangerous right; the system administrator has it by default).

The blocks of the screen:

1. “SMTP (outgoing mail)” — the mail server settings: the server, the port (usually 587), encryption, the sender, the login and the password (the password can only be written; it cannot be read back).
2. “Channels” — the “Add channel” button. A channel is a set of recipients: explicit addresses and/or roles. While there are no channels, the screen says: “No channels yet”. Then nobody receives notifications: the rules have nowhere to send to.
3. “Rules” — which events to send to which channel and with what severity. Rules direct events to channels, so you need a channel first. While there are no rules, it says so: “No rules yet”.
4. “Message templates” — what is sent for each event and to whom. Each recipient gets the message in their own language. An empty translation is replaced with the default language.
5. “Deliveries” — a log of sent emails. If nothing was sent: “No deliveries yet”.

What is sent:

- Reminders: a new reporting period of a project is open, or the submission deadline has passed and the grace period is running. One email per project and period, if the rule “Reporting period is open” is on.
- A summary of failures (background jobs, data collection, exports, database checks) — usually for administrators. A separate “Alerts” switch for a user turns on an hourly summary for them without a role in a channel.
- The emails “Sheet submitted” and “Sheet returned” work only if the matching rules are turned on on the mail channel. After a system update they are off until the administrator turns them on.

Important:

- Emails go to the email address from the account. Without an address, emails will not arrive.
- Set the full address of the application (the public address) in the settings, otherwise links in emails will not open.
- You need the customer’s mail server details: the address, the port, an account and permission to send for the application node.
- The number of test sends is limited: 5 a minute per user and 30 an hour for the whole system.

A step-by-step instruction is in the separate notifications guide.

## A7.2. Interface texts

![Interface texts: labels, messages and button texts, filters by language and key, the translation table](img/admin/admin_ui-strings.webp)

These are all the labels, messages and button texts of ECR. The source is English. If a translation is missing, the English text is shown.

- Filters on the left: “Language”, “Filter by key” and the switch “Missing only” (in the screenshot “100 / 9416”).
- On the right: the language choice, the buttons “Export CSV” and “Import CSV...”.
- Above the table — a summary by language: how many strings are translated and how many are missing.
- The table: “Key”, “Default language”, “Translation” and an “Edit” link for each row.

### Exporting and importing strings through CSV

You can change strings not only one by one but also with a file.

1. Choose a language in the list at the right above the table (not the default language but the one you want to translate). The upper “Language” choice on the left sets only which translation is shown in the table. So the “Translation” column holds English text while English is selected there.
2. “Export CSV” exports the strings of the chosen language to a file. The file has a “key” column and a column with the language code.
3. Correct the translations and save the file as CSV in UTF-8 encoding. The system rejects a file that is not in UTF-8 and gives a hint.
4. “Import CSV...” uploads the file. First the system always shows a check report without writing anything. The report shows errors by row. You can apply the file only with the button that appears after the report.
5. The default language (English) cannot be imported or exported: it serves as the reference. The first row of the file must contain the “key” column and the language column, an unclosed quotation mark in the file is also rejected, and the file size is limited.

![The language choice and the “Export CSV” and “Import CSV…” buttons above the strings table](img/admin/ui-strings-csv-import.webp)

You need the right to manage localization. Without it there is no import panel.

Strings are edited one by one. The administrator can change the text of a string, so the button names in your system may differ from those described in this guide.

## Frequently asked questions

- **Emails do not arrive.** Check that the recipient has an email address, that there is a channel and a rule, and that the mail server is set up. The “Deliveries” log shows the result of each send.
- **An empty translation.** The English text is shown in its place.

Step by step: [A15. How to: notifications and interface texts](a15-kak-uvedomleniya-i-stroki.md)
