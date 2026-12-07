<!-- audience: all -->
# 1. Sign-in and security

This section describes how to sign in to ECR Web, change your password and sign out.

![Sign-in page: the button to sign in with a Windows account, the user name and password fields, the language selector](img/user/login.webp)

## 1.1. How to sign in

The sign-in page may offer one or both methods. It depends on your server settings.

1. Select “Sign in with Windows” if you sign in with a domain account. You do not need to enter a password.
2. Or enter your “User name” and “Password” and select “Sign in”. This is a local account that your administrator gave you. The eye icon in the password field shows the characters you typed.
3. If both methods are available, the word “or” stands between them.
4. At the bottom of the page you can choose the interface language. The language choice appears only if more than one language is set up in the system. The application version is shown there too.

After you sign in, you go to the page you came from. For example, if you opened a link to a specific document, that document opens, not the general list.

If the password or the name is wrong, the system shows the same message. This is done on purpose, so that nobody can guess user names.

If you enter a wrong password several times in a row, the local account is blocked for a while. Wait and try again. If an administrator blocked the account, contact them.

## 1.2. If your session ended by itself

If an administrator changed your rights or your password while you were working, your next action shows a message: the session has ended, sign in again. This is a normal reaction of the system, not a failure.

## 1.3. Unsaved changes after signing in again

If unsaved edits to a document are left in the browser, a screen with two buttons appears after you sign in again:

- “Open document” — open the document and deal with the edits;
- “Discard” — give up the edits.

To learn more about how to restore edits, see section 4.

## 1.4. How to change your password

The “Change password” item is in the user menu (click your name in the top right corner).

![The “Change password” page: current password, new password, repeat of the new password](img/user/change-password.webp)

1. Enter your “Current password”.
2. Enter your “New password” and repeat it in the “Repeat the new password” field. Both values must match.
3. Select “Change password”. The button is inactive until the fields are filled in.

The requirements for the new password are written under the form: on the test server this is “At least 12 characters”. The requirements are shown in advance, not only after an error. Your organization sets the exact rules.

What you should know:

- The current password is always checked.
- For Windows domain accounts, the password cannot be changed on this page: the domain manages it.
- After you change your password successfully, all your other sessions (on other devices and in other tabs) end. The current session stays active.
- If an administrator reset your password, every page of the application redirects you to “Change password” until you change it. While the password is not changed, the menu is empty.

## 1.5. How to sign out

Open the user menu and select “Sign out”. You land on the sign-in page, even if the connection to the server was lost at that moment.

## Frequently asked questions

- **Why is the message the same for a wrong password and for a wrong name?** This protects against guessing user names.
- **Why was I thrown out of the system?** Most likely an administrator changed your rights or your password. Sign in again.
- **My menu is empty.** Most likely the system requires you to change your password. Change it.
