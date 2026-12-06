# Discord setup

Event Manager talks to Discord through a bot of its own. This page explains how
to make that bot, invite it to your server and connect it on the Settings page.
It covers the first part of the Discord work (#304): the settings, the token and
a connection check. Posting and the vote come later.

## 1. Create the application and the bot

1. Open the Discord Developer Portal (https://discord.com/developers/applications)
   and choose **New Application**. Give it a name people will recognise, such as
   "Event Manager".
2. Open **Bot** in the side menu. Discord creates the bot user with the
   application.
3. Under **Token**, choose **Reset Token** and copy the token. Discord shows it
   once. Treat it like a password: anyone who has it can act as the bot.

## 2. Intents: none needed

Leave every **Privileged Gateway Intent** off (Presence, Server Members, Message
Content). Intents control what Discord sends a bot over its live gateway
connection. Event Manager never opens that connection: it only calls Discord's
REST API when something happens in the app, so it needs no intents at all.

## 3. Permissions

The bot needs these permissions. The names and values are from Discord's
permissions reference (https://docs.discord.com/developers/topics/permissions):

| Permission | Value | Where | Why |
| --- | --- | --- | --- |
| View Channel (`VIEW_CHANNEL`) | `0x400` (1 << 10) | both channels | to see the channel |
| Send Messages (`SEND_MESSAGES`) | `0x800` (1 << 11) | both channels | to post the announcement |
| Embed Links (`EMBED_LINKS`) | `0x4000` (1 << 14) | both channels | so links in a post show a preview |
| Send Polls (`SEND_POLLS`) | `0x2000000000000` (1 << 49) | both channels | to post the vote |
| Manage Events (`MANAGE_EVENTS`) | `0x200000000` (1 << 33) | the server | to edit the server's scheduled events |

Added together these come to `562958543375360`, the number the invite link
below uses.

## 4. Invite the bot to your server

In the Developer Portal open **OAuth2**, then **URL Generator**. Tick the `bot`
scope, then the five permissions above, and open the generated link. Or build
the link yourself, with your application id (on the **General Information** page)
in place of `APPLICATION_ID`:

```text
https://discord.com/oauth2/authorize?client_id=APPLICATION_ID&scope=bot&permissions=562958543375360
```

Pick your server and choose **Authorize**. You need the Manage Server
permission on that server to add a bot.

A channel can take permissions away from the bot's role. If the connection
check below says a permission is missing in one channel, open that channel's
**Edit Channel**, then **Permissions**, and allow it for the bot.

## 5. Connect it in Event Manager

Open **Settings** in Event Manager's menu.

1. Turn on **Developer Mode** in Discord (User Settings, Advanced). Then
   right-click your server and choose **Copy Server ID**, and right-click each
   channel and choose **Copy Channel ID**. Paste them into **Server id**,
   **Announcement channel id** and **Poll channel id**, and choose **Save**.
   An id is 17 to 20 digits.
2. Paste the bot token into **Bot token** and choose **Save token**. The page
   then only says **Token set**. It never shows the token again, and no part of
   the app sends it back. **Replace** saves a new one; **Clear** removes it.
3. Choose **Check connection**. Each step says OK, Failed or Not checked, with a
   reason: whether a token is stored, whether Discord accepts it, whether the bot
   can reach the server and both channels, and each permission the bot is
   missing, named one by one.

The check reads the bot's permissions from Discord's own answers (the bot's
permissions in the server, and in each channel with that channel's own
settings applied). When Discord does not give an answer, the step says the
permissions could not be verified and lists what to check by hand.

**Automation** stays off. Once posting and closing the vote exist, turning it on
will let Event Manager post the vote and close it on its own on schedule. Today
it does nothing.

## Where the token is kept

- **In Azure**: in Key Vault, as the secret `discord-bot-token`, when the
  Function App has the app setting `EM_KEYVAULT_URI` set to the vault's address
  (for example `https://my-vault.vault.azure.net/`). The Function App reaches
  the vault with its managed identity, which needs the **Key Vault Secrets
  Officer** role on that vault (it reads, writes and deletes the secret). Both
  are infrastructure steps to do once in Azure; nothing in this repository sets
  them up. Without that setting (or with one that is not an `https://` address)
  the API refuses to store a token at all, logs an error naming
  `EM_KEYVAULT_URI`, and the page says the token was not saved: in Azure the
  token is never kept in Table Storage.
- **Locally**: without `EM_KEYVAULT_URI` the token is kept in plain text in the
  `DiscordBotToken` table of local storage (Azurite), but only when
  `AZURE_FUNCTIONS_ENVIRONMENT` is `Development`, which `func start` sets. This
  is for development only, and the API logs a warning the first time it uses
  that table.

The server and channel ids and the Automation switch are kept in the
`DiscordSettings` table. They are not secret.

## What this part does not do

- It does not post anything to Discord: no announcement, no vote.
- It does not close a vote, pick a winner or rename a scheduled event.
- Automation does nothing yet, whether on or off.
- It runs no timers.

Those come in the next parts of the Discord work (#305, #306, #307).
