# Companion Window

The companion window shows a vault item in its own window next to Command Palette. You can keep the window open beside another app and copy fields from it. A full vault window is planned.

## Window commands

- **Open in companion** is the first command in the more-commands menu of each vault item (`Ctrl+O` by default). Command Palette runs the first more-command on `Ctrl+Enter`, so `Ctrl+Enter` opens the item window.
- The Enter action of a note, card, identity, login without a URL or SSH key without a host opens the item window. Logins with a URL still open the website, and SSH keys with a host still open the SSH session. If the companion is not available, Enter opens the web vault.
- **Rotate password** is in the more-commands menu of each login that has a password, after the commands for the item type. It opens the item window and then the **Rotate password** dialog (see [Quick Rotate](#quick-rotate)). It never rotates until you select **Save**.
- **New Bitwarden item** is a top-level command in Command Palette. It opens an empty item window in create mode (see [New item](#new-item)). Search for it with words such as "new login", "new password", "note", "card" or "identity". You can also set an alias for it in Command Palette.
- **Generate password** is a top-level command in Command Palette. It opens the [password generator](#password-generator) in its own window. It needs no vault, so it works when you are logged out, locked or unlocked.
- **Generate password** and **Bitwarden settings** are in the Bitwarden page list in every state: logged out, locked, unlocked, while loading and when the Bitwarden CLI is missing.
- When the vault is locked, **New Bitwarden item** shows a message in Command Palette and opens no window.

The window opens in front with keyboard focus. Command Palette gives the extension the right to set the foreground window for each command, and the extension passes that right to the companion. If the window for an item is already open, the command brings that window to the front and loads the item again. You can open windows for more than one item at the same time.

## Scrolling

Every scroll area scrolls smoothly with the mouse wheel. Press the middle mouse button on a scroll area and move the pointer up or down to scroll. The farther the pointer is from the start point, the faster the scroll. Click, press `Esc`, or release the button after a move to stop.

## Item window

The title bar shows the item's icon and name, then the pencil button (**Edit**) and the red trash-can button (**Delete**) to the left of the close button. Edit and Delete have the size and hover style of caption buttons, and are disabled while the master password panel shows. At the top of the window are the item name, its website or card brand icon (or its type icon) and badges for the folder, organisation, favourite and master password re-prompt. The name is shortened when the window is narrow. For a login that has a password, a **Rotate** link is next to the **Password** label. The icons come from the same cache as Command Palette. The fields are grouped as Bitwarden Desktop groups them. Each group is one block of rows with its name above it:

| Item type | Groups |
|-----------|--------|
| Login | Login credentials (username, password, verification code), Autofill options (websites) |
| Card | Card details (cardholder name, brand, number, expiration date, security code) |
| Identity | Personal details (name, username, company), Contact info (email, phone, address) |
| Secure note | Additional options (notes) |
| SSH key | SSH key (private key, public key, fingerprint) |

All item types also show Custom fields, Additional options (notes) and Item history (created, last edited, password updated) when the item has them.

- Secret fields (password, card number, security code, SSH private key, hidden custom fields, notes) are masked. Select the eye button to show or hide one value.
- You cannot select the text of a shown password, card number, security code or verification code, so `Ctrl+C` cannot go around the extension's clipboard. A shown note or SSH private key lets you select part of the text. `Ctrl+C` or **Copy** in its menu sends the selected range to the extension, and the extension copies that part of its own value through the secure clipboard. The companion never puts the selection on the clipboard.
- For a login with old passwords, a **Password history** group with **Show password history** is below the fields. The group does not show when the item has no password history. It shows the date of each old password. The values are masked, and the copy button copies through the extension. The extension reads the history from its vault cache, so no Bitwarden CLI process starts.
- The copy button copies through the extension. Secrets are excluded from clipboard history and cleared after the time set in [Settings](Settings), also after you close the window.
- To type a field's value into another app, drag the field's label or row to a text box in that app. The value text itself stays selectable, so a drag on it selects text. A masked secret is sent with its real value and stays masked in the window. The drag does not use the clipboard. Windows does not let a drop reach an app that runs as administrator. If the item needs the master password, the window asks for it, then shows the field so you can drag it again.
- The verification code changes at the end of each period. The ring shows the seconds left in the current period. The ring and the number turn yellow for the last 5 seconds.
- The open button shows on a website and on any other text field whose value is a web address (`http` or `https`) or an address with one of these schemes, when an app on this computer is registered for the scheme: `ssh`, `ftp`, `sftp`, `irc`, `vnc`, `rdp`, `ms-rd`, `mailto`, `tel`. A website without a scheme, such as `github.com`, opens as `https`. Secret fields never have an open button. The extension checks the value again before it opens it. `file` addresses, paths and scripts do not open.
- When a save, a rotate or another change does not reach the vault, the window plays the Windows error sound, flashes its taskbar button until you switch to it, and shows a red message with a warning icon at the top of the item.
- A failed request shows as a yellow message at the top of the item. Red is used only for actions that you cannot undo. When an action fails because the item changed in the vault, the window reloads the item and a yellow message at the top says so.
- The result of a successful action (copy, save, rotate, attach, download or delete an attachment, copy from the generator) shows in a small toast at the bottom centre of the monitor that holds the window, above the taskbar, as in Command Palette. The toast names the field or file, never its value. It does not take focus, has no taskbar button and goes away after about 2 seconds. A new result replaces the text and starts the 2 seconds again.

- While a change that goes to Bitwarden runs (save, rotate, attachment upload, download or delete, archive or delete), a progress bar and a caption show under the item header, for example "Saving the new password to Bitwarden…" or "Uploading attachment…". The caption names the action, not each step, because the extension sends one reply when the action is done.

When the vault changes, for example after a sync, every item window loads the new data.

The window has a close button only, so it does not minimise or maximise. You can resize it.

### Attachments

The item window shows an **Attachments** group with the name and size of each file.

- The download button opens a save dialog. Bitwarden writes the file to the place that you select, so the file content never goes through the companion.
- **Add attachment**, the last row of the group, opens a file dialog and adds the file to the item. A file can be up to 500 MB.
- The red delete button asks first. You cannot undo an attachment delete.

Attachments need Bitwarden Premium, or an organisation item in an organisation that allows them. The window shows a message when Bitwarden refuses a file because of the plan, the 500 MB limit or the storage space. For an item with master password re-prompt, the attachments show after you verify, and each download, upload and delete asks for your master password outside the grace period.

### Field menu

Right-click a field row to open its menu:

- **Copy** copies the field, as the copy button does.
- **Edit** opens the whole item in edit mode. It shows only when you can edit the item. The form scrolls smoothly until the editor of the field that you right-clicked is in the middle of the window, and puts the keyboard focus on it. An editor near the top or the bottom of the form stops where the form ends. A secret field stays hidden. A field with no editor of its own, such as a read-only field, opens the form at the top.
- **Open URL** opens the value, as the open button does. It shows only when the field has an open button.
- **Always on top** works as in the window menu below.

### Always on top

Right-click the title bar or an empty area of the window, or a field row, and select **Always on top** to keep the window above other windows. A check mark shows in the menu and a pin shows in the title bar while it is on. New item windows use the same choice until the companion stops.

## Edit an item

Select **Edit** in the item window. The form opens from the extension's vault cache. An identity item, or an item with a boolean or linked custom field, an empty custom field, two custom fields with the same name or an empty website, opens after the Bitwarden CLI reads it, because the cache does not keep those values. **Save** reads the item from the Bitwarden CLI again, so passkeys and password history are kept. The form has the fields of Bitwarden Desktop:

| Item type | Fields |
|-----------|--------|
| Login | Username, password, authenticator key (TOTP), websites with match detection (default, base domain, host, starts with, exact, regular expression, never) |
| Card | Cardholder name, brand, number, expiration month and year, security code |
| Identity | Title, first, middle and last name, username, company, national insurance number, passport number, licence number, email, phone, address 1 to 3, city or town, county or state, postcode, country |
| Secure note | Notes |
| SSH key | Private key (masked, with a show button), public key, fingerprint. **Import from private key** fills the public key and fingerprint from an OpenSSH private key. |

All item types also have name, folder, favourite, master password re-prompt, notes and custom fields (text, hidden, boolean, linked). A linked field points to a field of the item type. You can add, remove and reorder websites and custom fields. When your account has organisations, **Owner** and **Collections** move a personal item into an organisation or change the collections of an organisation item. An organisation item needs at least one collection. An item cannot move back to your personal vault.

Bank account, driver's licence and passport items show read-only, with no **Edit** button.

- **Save** and **Cancel** are at the bottom right of the window while the form is open, and the header shows an **Editing** badge. The header and the title bar show the name as you type it.
- **Save** checks that the name is set, each new custom field has a name and the expiration month is 1 to 12. A missing name shows a yellow ring and a message below the name; the other checks show a yellow message above the form. A website can be any text, as in Bitwarden. A boolean custom field keeps its stored value until you change the switch. The extension then saves the item and reads it back to confirm the change.
- **Cancel**, or closing the window, asks before it discards changes that are not saved.
- If the item changed in the vault after you started to edit it, for example from another device, **Save** asks you to **Reload** the item and discard your changes, or **Keep editing**. The extension syncs the vault first, so **Reload** shows the server version.
- A save waits for Bitwarden for as long as it takes. If Bitwarden does not confirm the change, the window asks you to **Reload** the item to see what the vault holds.
- The generate button next to the password opens the [password generator](#password-generator). **Use password** puts the value in the password field.
- In a password box of the form or of the master password panel, press and hold the eye button to show the value. The value is masked again when you release the button.

**Add website** and **Add field** are the last rows of their groups. The reorder and remove buttons of websites and custom fields are not red, because **Cancel** undoes them.

The trash-can button opens a **Remove item** dialog that names the item. The red primary button is **Permanently delete**, the secondary button is **Archive**, and **Cancel** closes the dialog. When Bitwarden cannot archive the item (for example an organisation item, or an account without archive), **Move to Trash** replaces **Archive**, so a recoverable option stays available. The dialog stays open while Bitwarden runs the change and shows an error in the dialog when the change fails. After an archive, a move to the trash or a permanent delete, the window closes.

## New item

**New Bitwarden item** in Command Palette opens an item window in create mode. It is a top-level command and is also in the Bitwarden page list, after the vault items; type "new" to move it to the top. The header shows the type icon and a **New item** badge. The form starts as a login. The **Type** box at the top of the form changes it to a secure note, card, identity or SSH key. A type change keeps the name, folder, notes and favourite, and clears the fields of the old type. A new item can go into an organisation: select an **Owner** and at least one collection.

**Save** has the same checks as an edit, and the extension creates the item with `bw create item`, reads it back to confirm it and adds it to the vault cache, so it shows in Command Palette. The window then shows the saved item read-only. A later **Open in companion** for the item brings this window to the front.

**Cancel**, or closing the window, closes a new item window. It asks first when you typed something. If Bitwarden does not confirm the create, the window says so and keeps the form. The next **Save** asks **Save another copy?** before it sends the item again, because Bitwarden may have saved the first one. When the vault locks, new item windows close without saving.

## Password generator

The generate button in the edit form opens the generator in a dialog. **Generate password** in Command Palette (a top-level command, also in the Bitwarden page list) opens it in its own window. Only one generator window is open at a time: the command brings the open window to the front. The generator has two tabs:

| Tab | Options | Default |
|-----|---------|---------|
| Password | Length (5 to 128), uppercase, lowercase, numbers, special characters (`!@#$%^&*`), minimum numbers and minimum special characters (0 to 9), avoid ambiguous characters | 20 characters, uppercase, lowercase, numbers and special characters, at least 1 number and 1 special character, ambiguous characters avoided |
| Passphrase | Number of words (3 to 20), word separator (one character), capitalise, include number | 4 words, separated by `-` |

The generator options (Length, character types, minimums, avoid ambiguous, and the passphrase options) are collapsed behind an **Options** row by default. Select the row, or press Enter or Space on it, to expand it. The state is shared by the generator window and the **Rotate password** dialog until the companion closes. The generator window is sized to fit the collapsed options, grows when they expand, and shrinks back on collapse unless you have resized it.

The extension makes the values in its own process with the Windows cryptographic random number generator, with the same rules as Bitwarden. A passphrase uses words from the [EFF large word list](https://www.eff.org/dice). **Regenerate** makes a new value, the copy button copies it through the extension with the clipboard clear timer and shows **Copied** in the toast, and **Use password** puts it in the password field.

The generator window has **Save as new item** at the bottom. It opens a [new item](#new-item) window as a login, with the generated value in the password field. The edit form and the **Rotate password** dialog do not show this button.

**Generator history** lists the last 50 values that you copied, or that **Rotate password** saved, with their type and time. A value that you only generate, or put in the password field with **Use password**, is not in the history. The values are masked; the copy button copies through the extension. The history is kept in the extension memory only, is never written to disk, and is erased when the vault locks. The companion saves the generator options, but not the values, in `%LOCALAPPDATA%\HoobiBitwardenCommandPalette\companion-generator.json`.

## Quick Rotate

**Rotate** (next to the **Password** label in the item window of a login that has a password) or **Rotate password** (in the Command Palette more-commands menu) opens the **Rotate password** dialog in the item window:

1. The item's first website (a link that opens in your browser) and its username (with a copy button) are at the top, so you can sign in to the site from the dialog. The **Current password** row is below them. It is masked. Press and hold the eye button to show it; it is masked and cleared again when you release the button. The copy button copies it through the extension.
2. The generator is below it, with the saved options. Change the options or select **Regenerate** until you have the password that you want.
3. **Save** saves the value that the dialog shows. The extension uses its own copy of that generated value, so the saved password is the one that you saw. The save has the same checks as an edit: the item must not have changed in the vault, and the extension reads the item back and compares the password. The old password goes into password history.
4. The extension copies the new password with the clipboard clear timer.

**Cancel** closes the dialog and changes nothing. If Bitwarden does not confirm the save, nothing is copied and the window asks you to check the item. If the item changed in the vault, nothing is replaced or copied. For an item with master password re-prompt, the reveal, the copy and **Save** ask for your master password outside the grace period. The dialog closes when the master password panel shows, because the panel is behind it.

## Master password re-prompt

For an item with master password re-prompt, the window shows the item header and one inline panel, and no field values, until you verify your master password. The panel has a password box that has focus when the panel shows, and a **Verify** button. `Enter` also verifies. While the extension checks the password, the box and the button are disabled and the button shows a progress ring. A wrong password shows a message under the box, selects the text and returns focus to the box. When **Unlock with Windows Hello** is on in [Settings](Settings#unlock-with-windows-hello), a **Verify with Windows Hello** button shows under **Verify**. The extension asks Bitwarden Desktop for the Windows Hello check, so the companion cannot report a verification by itself. The progress ring shows until you finish the Windows Hello prompt. A cancelled or failed check shows a message under the box. A cancelled check counts as a failed attempt. When Windows Hello cannot run, the message gives the reason and no attempt is counted. Every action that needs the master password (show, copy, **Edit**, **Delete** and the other actions below) shows this same panel in place of the fields. `Esc` cancels the panel when it waits for an action. The window uses the re-prompt grace period of the extension (see [Settings](Settings)). A successful verification starts the grace period, and the extension sends the end time of the grace period with the item. While the grace period runs, the fields show a thin bar and the text **Locks in 0:42** that count down. At zero the window clears the shown values and the verification code, and the panel shows again. **Keep open** next to the countdown stops it for this window, so the fields stay shown. The extension grace period still ends, so a later show or copy asks for your master password again. The countdown also shows after you reload the item. A verification in Command Palette does not start the countdown in a window that is already open until the window reloads the item. During the grace period, you can show, copy and open values without a prompt. When the grace period is 0, the window asks for your master password for each show, copy or open action, and the verification code is masked. **Edit** and **Password history** use the same re-prompt. **Save**, **Archive**, **Move to Trash**, **Permanently delete**, owner or collection changes, attachment download, upload and delete, and **Rotate password** also ask for your master password outside the grace period, as the Bitwarden web vault does. When the grace period is 0, a save that also moves the item into an organisation asks twice. Five failed attempts start a 30-second cooldown.

If the item changes in the vault while the window is open, the window loads the new version and does not show or copy the old value.

### Re-prompt from Command Palette

A copy or open command in Command Palette for an item with master password re-prompt opens the **Master password required** window. Command Palette stays open behind it. The window shows the item name, a masked **Master password** box and **Verify**. **Verify with Windows Hello** shows when **Unlock with Windows Hello** is on in [Settings](Settings#unlock-with-windows-hello). A cancelled Windows Hello check shows no error and puts the cursor back in the password box. When Windows Hello cannot run, for example because the Bitwarden CLI is too old, the window shows the reason.

- The extension keeps the command in memory under a single-use token. The window sends the token with the password or the Windows Hello request. The extension checks it with the same code and the same cooldown as the item window, starts the grace period and then runs the command, for example the copy.
- A wrong password shows the error and keeps the window open and the password in the box. Five failed attempts start the 30-second cooldown.
- A successful check closes the window and returns focus to Command Palette. Command Palette stays open, also for a copy command that closes it without the re-prompt. The window shows no toast.
- **Cancel**, `Esc` or closing the window drops the token. A token also ends after 5 minutes and when the vault locks.
- Inside the grace period no window shows and the command runs at once.
- If the companion cannot start, the command shows a message to restart PowerToys or reinstall the extension.

## Login

When **Use API Key Authentication** is off, **Login to Bitwarden** opens the **Log in to Bitwarden** window. Command Palette stays open behind it. The window has these parts:

- **Email** and a masked **Master password** box with an eye button.
- **Two-step login**: **Auto-detect**, **Authenticator app** (the default), **Email**, **YubiKey OTP**, **Duo** or **WebAuthn (FIDO2)**. The first four set the method sent to the CLI if a code is needed. **Email** makes Bitwarden send the code at the first attempt. The choice is kept until the companion exits. **Duo** and **WebAuthn (FIDO2)** show a warning, because the CLI cannot complete these logins, and disable **Email**, **Master password** and **Log in**. The warning has a **Use API key login** button. It turns on **Use API Key Authentication** (the setting), closes this window and opens the **Log in with your API key** window. If the setting cannot be turned on, the warning shows the error and the window stays open.
- **Remember session** starts with the value of the setting. **Log in** saves the box value to the setting.
- A warning when a custom CLI data directory is set. A `bw login` that you run in a terminal must use the same `BITWARDENCLI_APPDATA_DIR`.
- A server picker at the bottom, on the email and password step (see [Server picker](#server-picker)).

**Log in** sends the email and password to the extension. The window then changes in place:

- When Bitwarden asks for a two-factor code, the window shows a **Verification code** box. The hint and the check for the code depend on the method. **Verify** sends the code with the email and password.
- When Bitwarden asks to verify a new device, the window shows a box for the 6 to 8 digit code that Bitwarden sent to your login email. **Verify device** sends the code.
- **Back** returns to the email and password and keeps both values. A wrong code shows the error and keeps the code.

A successful login closes the window and returns focus to Command Palette. The extension syncs the vault, and Command Palette then shows the vault. The email and password stay in the companion only until the window completes or closes. The companion then clears them. Closing the window, or **Back**, during a device verification stops the pending Bitwarden CLI process. `Enter` in a box submits. `Esc` and **Cancel** close the window.

If the companion cannot start, **Login to Bitwarden** shows a message to restart PowerToys or reinstall the extension.

## API key login

When **Use API Key Authentication** is on in [Settings](Settings), **Login to Bitwarden** opens the **Log in with your API key** window. Command Palette stays open behind it. The window has a **Client ID** box and a masked **Client secret** box, with an eye button to show the secret. `Enter` in either box logs in. `Esc` and **Cancel** close the window. A server picker at the bottom shows the current server (see [Server picker](#server-picker)).

The window stays open when you switch to another app, for example to copy the values from the web vault. While the extension logs in, the boxes and buttons are disabled. A failed login shows the error from the CLI and keeps the values. A successful login clears the values, closes the window and returns focus to Command Palette. Command Palette then shows **Unlock**. The window does not close when the vault is locked, because you are logged out, not locked.

## Server picker

Both login windows show the line **Accessing:** and the current server as a link, with a chevron, on the left of the button row. The link shows `bitwarden.com`, `bitwarden.eu`, or the host name of a self-hosted server, for example `vault.example.com`. The extension sends the current server when it opens the window. Select the link to open a menu with **bitwarden.com**, **bitwarden.eu** and **self-hosted**. A check mark shows the current server.

- **bitwarden.com** and **bitwarden.eu** save the server, with the same code as the **Server** section of the [Settings window](#server-url). There is no confirmation, because you are logged out. The link shows the new server at once. While the CLI changes the server, the window shows a progress bar with **Switching to** and the server, and its controls are disabled. A failed change shows a short error under the link, and the link goes back to the previous server.
- **self-hosted** opens the **Self-hosted environment** dialog. **Server URL** has the URL of the current self-hosted server, and is empty for the Bitwarden cloud servers. It must start with `http://` or `https://`. **Custom environment** is collapsed unless a per-service URL is set. It shows the seven optional URL boxes of **Advanced** in the **Server** section, with the same placeholders. The dialog content scrolls when it is taller than the window. **Save** closes the dialog at once, and the login window switches the server in the background as for the cloud servers. An empty **Server URL** keeps the dialog open with an error. An error from the CLI shows under the link on the login window, and **self-hosted** opens the dialog again with the values you typed. **Cancel** leaves the server as it was.

The picker does not show on the two-factor and device verification steps, and it is disabled while a login runs.

## Unlock

When the vault is locked, **Unlock Vault** opens the **Unlock your vault** window. Command Palette stays open behind it. The window has a masked **Master password** box with an eye button, a **Remember session** box, an **Unlock** button and **Cancel**. **Unlock with Windows Hello** shows when **Unlock with Windows Hello** is on in [Settings](Settings#unlock-with-windows-hello). `Enter` in the password box unlocks. `Esc` and **Cancel** close the window.

- **Remember session** starts with the value of the setting. **Unlock** saves the box value to the setting.
- **Unlock** and **Unlock with Windows Hello** disable the boxes and buttons while the extension works. Windows Hello waits for the Windows Hello prompt.
- A cancelled Windows Hello check shows no error and puts the cursor back in the password box. When Windows Hello cannot run, for example because the Bitwarden CLI is too old, the window shows the reason.
- A wrong password shows "Invalid password entered" and keeps the window open and the password in the box. Other CLI errors show as the CLI reports them.
- A successful unlock clears the password, closes the window and returns focus to Command Palette. Command Palette then loads the vault and shows the item list.
- If the CLI reports that you are not logged in, the window closes and Command Palette shows **Login to Bitwarden**.
- The window stays open when the vault is locked, because it is the way to unlock.
- The item in Command Palette still starts Windows Hello at once when **Automatically Prompt for Biometrics** is on, and it opens the window when Windows Hello fails.

## Server URL

The **Server** section is the first section of the Settings window. It has these parts:

- **Region** is **Bitwarden.com**, **Bitwarden.eu** or **Self-hosted**. The box starts with the region of the current server.
- **Server URL** always shows. For **Bitwarden.com** and **Bitwarden.eu** it is read-only and shows `https://vault.bitwarden.com` or `https://vault.bitwarden.eu`. It follows the selection in the **Region** box. For **Self-hosted** it is editable. It must start with `http://` or `https://`. A change saves when you press `Enter` or move to another control. Choosing **Self-hosted** alone changes nothing until the URL is saved.
- **Advanced** shows for **Self-hosted**, under **Server URL**. It is collapsed by default. Select the row to show seven optional URL boxes: **Web Vault URL**, **API URL**, **Identity URL**, **Icons URL**, **Notifications URL**, **Events URL** and **Key Connector URL**. Each box shows the address it derives from **Server URL** as a placeholder, for example `https://vault.example.com/api`. The placeholder changes as you type the server URL. When **Server URL** is empty or not valid, the placeholder shows the example address. Leave a box blank to derive the address from **Server URL**. A URL in a box must start with `https://`. A change saves with **Server URL** in the same way, and the boxes show the overrides that the Bitwarden CLI has stored.

Choosing **Bitwarden.com** or **Bitwarden.eu** saves the server at once. The Bitwarden CLI changes the server only while you are logged out, so a change logs out of a locked or unlocked vault first. While you are logged in, the description of **Region** reads "Changing the server logs you out", and each change asks for confirmation in a **Change server?** dialog. **Cancel** keeps the server and shows "The server was not changed." under the control. A URL that is not valid, or an error from the CLI, shows under the control. A saved server leaves you logged out, and Command Palette then shows **Login to Bitwarden**. While you are logged out, you can also change the server in the [server picker](#server-picker) of a login window.

## Settings window

**Bitwarden settings** is a top-level command in Command Palette. Typing "settings" in the vault browser also lists it. It opens the **Bitwarden settings** window, and it works when you are logged out, locked or unlocked. Command Palette closes, and the window is a normal window like the item windows.

The window shows every setting of the [Settings](Settings) page, in the same order and in the same sections. A new setting appears in the window without a change to the companion.

- A toggle is a switch. A choice is a drop-down list. A text setting is a box that saves when you press `Enter` or move to another control.
- Each control shows its name and its description.
- A setting with sub-settings is a collapsible group. The group is collapsed by default. Select the row, but not its own switch, to open or close it. A search match on a sub-setting opens its group. A sub-setting sits indented under its parent. The window hides it while the parent is off and shows it when you turn the parent on. A hidden setting keeps its value. **Automatically Prompt for Biometrics** sits under **Unlock with Windows Hello**, **Show Context Tag** and **Context Items Limit** sit under **Context Awareness**, **Clipboard Clear Delay** sits under **Auto-Clear Clipboard**, and **Watchtower**, **Protected**, **Passkey**, **TOTP** and **Organisation** sit under **Show Tags**.
- **CLI Path Override** and **CLI Data Directory Override** are switches. When a switch is on, a **CLI path** or **CLI data folder** box opens under it. When it is off, the box is hidden and keeps its value.
- **Use CLI Path as Data Directory** sits under the **CLI path** box and shows only while that box is not empty.
- An empty **CLI path** box shows the `bw` path in use as placeholder text. An empty **CLI data folder** box shows the folder that holds `data.json`.
- Each row under **Show Tags** shows a preview of its tag, with the text and colour of the tag in the vault list. **TOTP** and **Organisation** follow the selected option and show no preview for **Off**. The previews show together when the group is open.
- The tooltip of the **CLI path** box shows the `bw` path in use and where it came from: set in the box, installed by the extension, found on `PATH` or not found. The window searches `PATH` once and keeps the result until a setting changes.
- **Unlock with Windows Hello** shows a status mark next to its name while it is on: a check mark when Bitwarden Desktop is reachable, a warning mark when it is not. The tooltip and the screen reader name give the same text. Reachable means the Desktop pipe server is a Bitwarden-signed program. The check reads the program path in a way that Bitwarden Desktop allows, so a running Desktop shows as reachable. The window checks at most once every 5 seconds.
- An option of **TOTP** or **Organisation** can have a tooltip that explains it.
- A drop-down list is as wide as its widest option.
- The **Server** section is above all other sections (see [Server URL](#server-url)).
- **Keyboard shortcuts**, in the **Shortcuts** section below it, opens the shortcuts page in place of the settings list. A back arrow in the page header, or `Esc`, returns to the settings (see [Keyboard Shortcuts](Keyboard-Shortcuts)).
- **Logs**, under **Debug Logging** in the **Diagnostics** section, opens the log folder in File Explorer.
- The **Help and feedback** section has **Report a bug**, **Request a feature** and **Project on GitHub**. Each opens a page in the browser.
- The **About** section shows the app name, the version with the short commit and the copyright line. **Support** opens the donation page. **Check for updates** has a **Check now** button and a status line. The check runs only when you select **Check now**. A Dev build does not check. For a Microsoft Store install the **Install update** button installs the update or opens the Store update list, and the status line reports if the install did not complete. For a sideloaded install the **View release** button opens the GitHub release. See [Update check](Architecture#update-check).
- The search box in the title bar filters the settings, the **Help and feedback** rows and the **About** rows by name and description, without regard to case. A section header shows only while the section has a matching row. A match on a hidden setting shows its parent, so you can turn the parent on.
- The content stays centred, at most 880 pixels wide.
- `Ctrl+F` moves the focus to the search box. `Esc` clears the search and the full list returns, scrolled to the top.
- The window opens with the focus in the search box.
- A change applies at once and has no **Save** button.
- If the extension refuses a value, the control goes back to its old value and the window shows the reason under the control.
- A change made by the extension while the window is open shows in the window. The window keeps the focus, the scroll position and a text box that you are editing.
- Turning **Use API Key Authentication** on or off logs you out.
- The window stays open when the vault is locked.

## Locked vault

When the vault locks or auto-locks, every item window removes the values it shows, closes an open edit form without saving, stops the verification code and shows that the vault is locked. New item windows close without saving. An open generator, in a dialog or in its own window, removes its value and history. Unlock the vault in Command Palette. The open item windows then load the item again.

See [Architecture](Architecture) for the process model and the pipe protocol.
