<!-- audience: admin -->
# A15. How to: notifications and interface texts

Step-by-step recipes for the “Operate” group: mail, channels and notification rules, message templates and interface texts. The Notifications screen and the catalog of interface texts are described in section [A7](a07-uvedomleniya-i-stroki.md).

## A15.1. How to set up outgoing mail (SMTP)

Goal: turn on sending notifications by e-mail.

**Who can:** the “System administrator” role.

1. Open “Notifications” in the “Operate” group.
2. In the “SMTP (outgoing mail)” block, fill in “Server” and “Port”, and choose “Encryption”.
3. Fill in “Sender address” and, if needed, “Sender name”.
4. In the “Authentication” field, choose how to sign in to the mail server. The password is write-only: after saving, it is not shown again.
5. Turn on “Use these settings”.
6. Click “Save SMTP settings”.

![The “SMTP (outgoing mail)” block: the fields “Server”, “Port”, “Encryption”, “Sender address”, “Sender name”, “Authentication” and the “Use these settings” checkbox](img/admin-howto/a15-notifications.webp)

**Result:** the settings are saved. While they are off, the process configuration is used; once they are on, these values are used. If mail is not set up, the screen reports that events stay in the queue.

**If it does not work:**
- The message that mail is not set up does not go away. Check the server, port and encryption, then save the settings again.
- The test message does not arrive. The “Send test message” button sends a real e-mail to the address in the test field. Check the address and the recipient’s spam folder.

## A15.2. How to add a notification channel

Goal: set the recipients who receive certain notifications.

**Who can:** the “System administrator” role.

1. In the “Channels” section of the “Notifications” screen, click “Add channel”.
2. In the dialog, fill in “Name” and “Transport”. The server and login come from the SMTP settings.
3. In the “Recipients” field, enter the addresses separated by commas.
4. In the “Recipient roles” field, choose roles: active users of these roles who have an e-mail address get the message in their own language.
5. If needed, fill in “Subject prefix”: it is added to the start of the subject of every message from this channel.
6. Click “Save”.

![The “Channel” dialog with the fields “Name”, “Transport”, “Recipients”, “Recipient roles” and “Subject prefix”](img/admin-howto/a15-channel-dialog.webp)

**Result:** the channel appears in the “Channels” section. While there are no channels, the screen says that no one receives notifications because the rules have nowhere to send them.

**If it does not work:**
- Mail does not reach a role. The users of this role have no e-mail address filled in (A13.3).
- The channel is not created. Check that SMTP is set up (A15.1).

## A15.3. How to review notification rules

Goal: see which events are sent to which channels.

**Who can:** the “System administrator” role.

1. Open the “Rules” section of the “Notifications” screen.
2. Look at the list of rules. If there are no rules, the screen says so.
3. For each rule, check the channel it corresponds to.

**Result:** you see which events go out and to whom.

**If it does not work:**
- A rule does not fire. Check that the channel has recipients and that mail is set up.

## A15.4. How to change a message template

Goal: change the text of an e-mail sent for an event.

**Who can:** the “System administrator” role.

1. Open the “Message templates” section of the “Notifications” screen.
2. Choose a template and change its text.
3. Click “Save template”. To discard the change, click “Cancel”.

**Result:** new e-mails are sent with the new text.

**If it does not work:**
- E-mails still have the old text. Check that you saved the template and that the right template is selected.
- The “Save template” button is unavailable. Check that the text has changed.

## A15.5. How to change the text of an interface string

Goal: correct a label in the interface without changing the program.

**Who can:** a role with the “Manage localization” permission (System.ManageLocalization).

1. Open “Interface texts” in the “Operate” group.
2. Find the string in the table by the “Key” column. The columns are “Key”, “Default language” and “Translation”.
3. In the string’s row, click “Edit”.
4. Enter the new translation and save it.

![The interface texts: the columns “Key”, “Default language”, “Translation” and the “Edit” button](img/admin-howto/a15-ui-strings.webp)

**Result:** the new text appears in the interface in this language. An ordinary update does not overwrite an administrator’s correction: it is kept while your text is in the database.

**If it does not work:**
- The changed text does not appear. Refresh the page or sign out and sign in again.
- The string is not in the table. The key may belong to another part of the screen. Check the export (A15.6).

## A15.6. How to export and import interface strings as CSV

Goal: translate strings in a table, or send them to a translator and load them back.

**Who can:** a role with the “Manage localization” permission.

1. Open “Interface texts”.
2. Click “Export CSV” to export the table.
3. Edit the translations in the file.
4. Click “Import CSV…” and choose the file.

**Result:** the translations are updated by the keys in the file.

**If it does not work:**
- The import does not accept the file. Save the file in the same format and with the same columns as the export.
- Some strings were not updated. Check that the key in the file matches the key in the table.
