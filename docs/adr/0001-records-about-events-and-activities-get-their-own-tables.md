# Records about Events and Activities live in their own tables

Comments (many per Activity) and Event metrics (one set per Event) are stored as their own rows in their own tables, `ActivityComments` and `EventMetrics`, each row with its own eTag, and are read and written through their own routes. They are not properties of the Event or Activity row. We chose this because an Activity can win many Events, so a list on its row would grow without bound and make every Comment edit conflict with every Activity edit (409), and because an Event save that rewrites its Selections must not be able to overwrite Event metrics. Deleting an Activity deletes its Comments, and deleting an Event deletes its Event metrics row. A Comment written from an Event keeps that Event's id (`eventId`) when the Event is deleted, even though it no longer points at anything.

Amended 2026-11-21: in #146 this paragraph replaced "Deleting an Event or Activity deletes its rows in these tables" with the two deletes above, so deleting an Event deletes only its Event metrics row and leaves the Comments written from it, which keep its `eventId`.

An Activity's old single text becomes its first Comment through a conversion that runs in the background each time the API host starts (#130). It needs no manual step, never edits the Activity row, dates the Comment by the row's last write, and is idempotent: the Comment id is derived from the Activity id and only inserted, and a marker row in `ActivityComments`, under its own `Migration` partition, makes every later start skip the pass, so a converted Comment that was deleted stays deleted.

Amended 2026-11-26: the conversion was removed in #247. Stored data was left as it was, the marker row included, and the API no longer turns an Activity row's old text into a Comment.

Amended 2026-12-20: #305 and #306 added a third table on the same rule, `DiscordPosts`, one row per Event keyed by the Event id. It holds the Discord channel and message ids of the Event's announcement, poll and result message, the poll's answer map, the post's claim, and once the vote is closed, its pick. Every path that removes an Event removes its row: the Event delete (`DELETE /api/events/{id}`, a retried one included), and every Occurrence a Series cancel or a Series edit (either scope) deletes (`SeriesOccurrences.DeleteOneAsync`); a post that finds its Event deleted after it claimed the row deletes that row too. The messages in Discord are not deleted.

Activity performance is computed in the browser, by the same code that builds the Stats page, from the Events, Event metrics and Like counts, and is not stored. There is no server route for it. Table Storage has no transactions across tables, so a stored copy would drift from the Events it summarises. If reads get slow, a stored copy can be added behind a read route without changing the pages.

## Considered Options

- A list of Comments and the metric fields on the Activity and Event rows, saved with their `PUT`: rejected for the reasons above.
- A stored Activity performance table rewritten on every Event save, delete and metrics edit: rejected for drift; kept as the escape hatch.
- A server route that computes Activity performance: rejected, because the Stats page already computes Offered, Wins and Last offered in the browser and the new numbers are two more inputs to that code.

## Consequences

- A Comment or metrics write can succeed while a related Event or Activity write fails; each route is its own atomic unit.
- Event snapshots stop copying an Activity's Comments.
- The browser needs Event metrics for every Event with the Like counts joined in, so the API offers one bulk read for that.
