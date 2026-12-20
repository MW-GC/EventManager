# Discord setup

Event Manager talks to Discord through a bot of its own. This page explains how
to make that bot, invite it to your server and connect it on the Settings page.
It covers the settings, the token and a connection check (#304), posting an
Event's announcement and vote (#305), and closing the vote (#306).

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
| Read Message History (`READ_MESSAGE_HISTORY`) | `0x10000` (1 << 16) | the poll channel | to read the vote's results when it closes |
| Manage Events (`MANAGE_EVENTS`) | `0x200000000` (1 << 33) | the server | to edit the server's scheduled events |

Added together these come to `562958543440896`, the number the invite link
below uses. A bot invited before Read Message History was added (with
`562958543375360`) needs it given by hand: in the poll channel's **Edit
Channel**, **Permissions**, or on the bot's role.

## 4. Invite the bot to your server

In the Developer Portal open **OAuth2**, then **URL Generator**. Tick the `bot`
scope, then the six permissions above, and open the generated link. Or build
the link yourself, with your application id (on the **General Information** page)
in place of `APPLICATION_ID`:

```text
https://discord.com/oauth2/authorize?client_id=APPLICATION_ID&scope=bot&permissions=562958543440896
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

**Automation** is off until you turn it on. See "Posting an Event" below for what
it does. **Close votes automatically** is off until you turn it on too. See
"Closing the vote" below.

To switch every Discord button and timer off at once, **Clear** the bot token
(step 2). **Post to Discord**, **Post again (replace)** and **Close the vote and
pick the winner** then refuse with "No bot token is stored. Save it on the
Settings page first." and send nothing (an Event already posted, or a vote
already closed, still gets its stored answer), and **Automation** and **Close
votes automatically** do nothing. The two switches keep their setting.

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

The server and channel ids and the two switches are kept in the
`DiscordSettings` table. They are not secret.

## Posting an Event

Open an Event's **Details** and choose **Post to Discord**, next to **Copy
announcement**. The bot posts two messages:

- **The announcement**, to the announcement channel: the same text **Copy
  announcement** copies. Discord takes at most 2000 characters in a message.
  When an announcement is longer (only possible with very long names), the bot
  leaves out whole lines from the end, adds a line with "…", and says so.
- **The vote**, a native Discord poll, to the poll channel. The question names
  the Event (at most 300 characters). There is one answer per Selection, in slot
  order, written "Game: Activity" (at most 55 characters each; a longer one is
  shortened with "…" and the page says which). Each voter picks one answer.

The vote closes 24 hours before the Event starts, so nobody has to close it
early. Discord counts a poll's length in whole hours, at least 1 and at most 768
(32 days). So an Event that gets the vote must start at least 25 hours from now.
A closer one gets nothing, not even the announcement, and the page says how
close it is. One 793 hours (just over 33 days) or more away gets nothing yet:
post it later.

The vote's end is fixed when the poll is posted: moving the Event's date
afterwards does not move the end of the poll.

An Event with fewer than 2 Selections, or whose Winner is already chosen, gets
the announcement only, at any time before it starts, and the page says why.

Once an Event is posted, the details say **Posted to Discord** and the date, and
the button becomes **Post again (replace)**. Replacing asks first. It deletes
the bot's announcement and vote (votes already cast are lost) and then posts
both anew. When a message cannot be deleted, nothing new is posted. A message
someone already deleted by hand counts as deleted.

A double click, two admins, or the button and Automation at the same moment
still give one post: the first one claims the Event's post, and the second one
is told the Event is already posted, or is being posted. When the vote fails
after the announcement was posted, the announcement stays. The next **Post to
Discord** posts only the vote.

A post that stopped after Discord created a message but before its id was
stored (the app crashing, for example) is finished by the next post, which
sends that message again. Within Discord's nonce window (a few minutes) Discord
returns the first message instead. After a crash, though, the claim holds the
post for 5 minutes, and a repeat after the nonce window can post the
announcement or the poll a second time. Votes cast on the orphaned poll are not
counted, and you can delete the extra message in Discord.

No post can ping anyone. Every message is sent with Discord's mentions turned
off, so a name containing `@everyone` or a user mention notifies nobody.

The bot uses **Send Messages** and **Send Polls** (with **View Channel**) in
each channel. The connection check also requires **Embed Links** in both
channels, so links in a post show a preview, and **Manage Events** on the
server, to edit the server's scheduled events (a later part, #307). It names any
of them that is missing. Deleting its own messages needs no extra permission.

### Automation

With **Automation** on (Settings), Event Manager checks every 15 minutes, in
UTC. It posts every Event that is not posted yet, starts between 25 hours and 7
days from now, and has its Selections. It never posts more than 5 Events in one
check, soonest first; the rest wait for the next check. It does nothing while
Automation is off, no token is saved, or either channel is not saved. It uses
the same post as the button, so it never posts an Event twice either.

Automation also finishes a post that was left incomplete: one whose vote failed
after the announcement went out, or whose first try failed. Every 15 minutes,
while the Event is 25 hours to 7 days away, it tries again and posts only what
is missing. There is no limit on these tries and no pause between them. A post
that someone is posting at that moment is left alone. Events never tried come
first in each check, so posts that keep failing never hold up a new Event.

### Closing the vote

Once an Event's vote is posted, its **Details** offer **Close the vote and pick
the winner**. It ends the poll in Discord at once if it is still running, reads
the count and sets the Event's Winner:

- The answer with the most votes wins. Votes are counted by Discord's answer ids
  against the answers stored when the vote was posted, never by their text.
- A tie is drawn at random among the tied answers, and the result says so.
- When nobody voted, nobody is picked and the Event keeps its Selections. The
  details say "Nobody voted. Pick the winner by hand."
- Discord makes its final count just after a poll ends. Until it is done the
  details say "Discord is still counting. Try again in a minute." and nothing is
  picked.

The bot then posts one message in the poll channel, such as "The vote for Game
night is closed: Kart: Grand Prix wins (3 votes).", and the details show the
result. A vote is closed once: closing it again only shows the stored result. If
the Event already has a Winner, its vote is not used. If someone picks a Winner
by hand while the vote is closing, that Winner stays and no message is posted.

A close that stops halfway (Discord or storage failing) is finished by the next
close, always with the same winner. If the result message was posted but not
stored, a close within Discord's nonce window (a few minutes) still gives one
message; a later one, such as the next automatic check, can post it a second
time, and you can delete the extra one in Discord.

**Close votes automatically** (Settings) checks every 15 minutes, in UTC. It
closes every vote whose poll Discord has ended (24 hours before the Event
starts), soonest Event first, at most 5 in one check, through the same close as
the button. It never ends a poll early, and does nothing to an Event that has
started. A vote Discord is still counting is tried again in the next check; one
that ended with no votes is not.

Reading the count needs **Read Message History** in the poll channel. The
connection check names it when it is missing.

### Where the posts are kept

What was posted for each Event (the channel and message ids, when it was posted,
which poll answer stands for which Activity, and once the vote is closed, when,
what it picked and the result message's id) is kept in the `DiscordPosts`
table, one row per Event, apart from the Event itself (ADR 0001). Closing the
vote writes only the Event's Winner on the Event itself. The table is created
the first time it is used; nothing needs to be set up. Deleting an Event deletes
its row, but **not** its messages in Discord: delete those by hand if you want
them gone.

### Running against a fake Discord (development only)

`EM_DISCORD_API_BASE` points the bot at another address instead of
`https://discord.com/api/v10/`, such as a fake Discord on your machine. It is
honoured only when `AZURE_FUNCTIONS_ENVIRONMENT` is `Development`. Anywhere else
it is ignored, so an app in Azure can never send the bot token to another host.

## What this part does not do

- It does not rename the Discord scheduled event to the winning Activity: the
  result is posted as a message in the poll channel instead.
- It never deletes Discord messages on its own: only **Post again (replace)**
  does. A replace deletes the vote, and with it the closed result stored for it
  (the result message itself stays in Discord).

The scheduled-event part comes with the next part of the Discord work (#307).
