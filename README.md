# NerdHub-Backend

[Member guide](https://github.com/TheNerdsHub/NerdHub-Docker/wiki/Member-guide) · [Full feature wiki](https://github.com/TheNerdsHub/NerdHub-Docker/wiki) · [Development notes for agents](AGENTS.md)

This repository contains the .NET 10 backend for the NerdHub application. It serves as a RESTful API for managing game data, user information, and application versioning.

The [product backlog and verification record](docs/nerdhub-backlog.md) covers the December 2026 changes, migration guides and remaining live checks.

## Features

- **Game Management**: Endpoints for fetching and managing game details.
- **Steam Integration**: Integrates with the Steam Web API to retrieve comprehensive game information.
- **Data Storage**: Uses MongoDB to store game data and user mappings.
- **Versioning**: An endpoint to check the current version of the API.

## Key Files

- `Controllers/CatalogController.cs`, `ManualGamesController.cs` and `GameLookupController.cs` handle library browsing, edits and bot queries.
- `Services/GameMerges.cs`, `GameOffers.cs` and `PartyPlanner.cs` resolve titles, regional offers and playable modes.
- `Services/SteamHttp.cs`, `SteamLibrarySync.cs` and `SteamPriceRefresh.cs` handle Steam requests, library updates and price batches.
- `Models/GameDetails.cs` represents a persisted edition. `GameDetailResponse`, `CatalogCard`, `GameOffer` and `PartyCandidate` describe client responses.
- `Models/Steam/`: Steam's wire format, mapped into the domain model on ingest. Keep the
  two separate — merging them is what previously let Steam's naming and type quirks leak
  into the API contract.
- `Program.cs`: The main entry point and configuration for the application.

## Game Identity

A game is its own entity, identified by an ObjectId `_id`. Storefront identifiers are
**attributes** of that entity, not its identity:

| Field | Meaning |
|---|---|
| `_id` | The game's identity. Independent of any storefront. |
| `appid` | Steam's app id. Null for games that are not on Steam. |

Each edition has its own document. Group membership in `gameMerges` lets catalog and
Discord searches return one title while preserving the original editions. The combined
owner count is for browsing. Party Play checks each copy’s edition and store separately.

> **`appid` uniqueness is enforced by a sparse unique index** (`ux_appid`), created at
> startup by `Services/MongoIndexInitializer.cs`. It was previously a free side effect of
> `appid` being `_id`. The guarantee is equally strong, but it now lives in an index —
> **do not drop `ux_appid`**.
>
> Two details are load-bearing, both verified against a real server with `explain()`:
>
> - The index is **sparse, not partial**. A partial index is only consulted when the query
>   predicate contains its filter expression, and every lookup here is a bare equality
>   (`{appid: 220}`). A `$type`-partial index produced a `COLLSCAN`; the sparse index
>   produces an `EXPRESS_IXSCAN`.
> - `GameDetails.Appid` is `[BsonIgnoreIfNull]`, so a non-Steam game **omits** the element
>   rather than storing `appid: null`. A sparse index skips missing fields but still
>   indexes explicit nulls, so storing null would let only one Steam-less game exist —
>   the second would fail with a duplicate-key error.

### Migrating a Pre-ObjectId Database

Documents keyed by an int `_id` are deliberately **not** readable by the current model —
they throw on first read rather than half-working. Migrate with the stack stopped:

```js
// 1. Back up first:  mongodump --db NH-Games --collection games
db.games.aggregate([
  { $set:   { appid: "$_id" } },
  { $unset: "_id" },
  { $out:   "games_v2" }
])

// 2. Verify counts match, and that no app id is duplicated:
db.games_v2.aggregate([
  { $group: { _id: "$appid", n: { $sum: 1 } } },
  { $match: { n: { $gt: 1 } } }
])   // must return nothing

// 3. Swap, keeping the original until a full update cycle has run cleanly:
db.games.renameCollection("games_old")
db.games_v2.renameCollection("games")
```

## Wire Contracts

`Tests/Fixtures/*.snapshot.txt` pin two contracts that cannot be broken silently: the JSON
served to the frontend and Discord bot, and the BSON element names already stored in Mongo.
If a change to `Models/` makes those tests fail, the diff is telling you which clients or
which stored documents you are about to break. Update the snapshots deliberately, never
by pasting in whatever the code now emits.

The Docker integration suite checks the live OpenAPI operation list, runs the same
edition and price examples through browser and Discord endpoints, and checks output
against both TypeScript clients with `tests/check-contracts.mjs`.

## Getting Started

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- A running MongoDB instance
- A Steam Web API key for Steam libraries, wishlists and achievements

### Configuration

1.  Create a `.env` file in the root of the project.
2.  Add the following environment variables to the `.env` file:
    ```
    BACKEND_MONGO_URI="mongodb://root:root@localhost:27017/"
    BACKEND_STEAM_API_KEY="your-steam-api-key"
    BACKEND_CORS_ORIGINS="http://localhost:5173"
    VERSION="dev-prerelease"
    ```

### US storefront prices

Use **Admin → Maintenance → Catalog Updates → Backfill ITAD IDs** or post `{"kind":"itad-backfill"}` to
`/api/update-jobs` to populate missing `itadId` values without a pricing key. Games with no linked
Steam app use IGDB product IDs from supported PC stores. Conflicting or missing matches stay
unlinked and can be retried. Blacklisted Steam apps are skipped. Game details link to the matched
IsThereAnyDeal page. Price updates also fill missing IDs and reuse existing matches.

The existing price job refreshes US storefront listings for IGDB-linked games, including older links.
Set `Itad__ApiKey` (`ITAD_API_KEY` in Compose) for [IsThereAnyDeal](https://docs.isthereanydeal.com/) prices.
Check ITAD access terms before enabling it for a private group. Keep the default Steam region of US/USD for comparisons.

The job matches exact shop product IDs, preferring a linked Steam app ID. Listings without a match can appear
without a price. Catalog cards, sale filters and price sorts use the cheapest current US PC offer across
direct stores and third-party sellers. Steam wins ties. Console listings are links only.
A failed ITAD batch keeps previous offers marked as last known and excludes them from comparisons.
`bestOffer` and `steamOffer` carry store, currency where priced, observation time and
expiry when known. Exact App ID lookups use the matched edition. Steam and storefront
refreshes stream projected batches. Progress separates attempted, matched, skipped,
failed and superseded writes. Store discovery can reuse a check for seven days.

### IGDB Metadata

For existing Steam games, use **Admin → Platforms & Stores → Match Steam Games to IGDB**. This looks up each Steam App ID and verifies it on the exact IGDB game. A unique match adds platform and store information while retaining the Steam record and manual edits. **Review Steam Games for IGDB** opens decisions that need an admin. Future imports and Steam detail updates can queue this work automatically. See the [metadata flow and audit](docs/metadata-flow.md) and the [illustrated guide](https://github.com/TheNerdsHub/NerdHub-Docker/wiki/Steam-and-IGDB).

The admin console lists catalog games without a metadata provider and flags entries waiting
for a Steam metadata sync. For non-Steam games, search IGDB from the queue and choose a
match. NerdHub stores the IGDB ID and fills available descriptions, covers, genres, release dates,
developers, and publishers. Existing descriptions and covers take priority.

A confirmed match imports platform names, recognized products and store websites. Use **Admin → Platforms & Stores → All IGDB matches → Refresh Platform & Storefront Availability** after upgrading. The job refreshes existing linked editions without a separate pricing key. It supports one edition or only those missing automatic links. See [store discovery and filters](docs/storefronts/README.md) for scope and [editing](docs/game-editor.md) to preserve individual corrections.

Register a [Twitch developer application](https://api-docs.igdb.com/#getting-started) and set
`Igdb__ClientId` and `Igdb__ClientSecret` in the backend environment. The queue is available
without credentials. For Compose, use `IGDB_CLIENT_ID` and `IGDB_CLIENT_SECRET` instead.

### SteamGridDB artwork

Set `SteamGridDb__ApiKey` on the server or `STEAMGRIDDB_API_KEY` in the private
Compose environment and recreate the app. **Edit Game → Artwork → Find Artwork on
SteamGridDB** lets an admin select a credited header and portrait independently.
It uses the linked Steam app ID or a title match you choose. The browser only
receives local previews. A blank key hides the picker and preserves saved artwork.
See [matching, validation and delivery](docs/wide-artwork.md#optional-steamgriddb-source).

### Running Locally

To run the backend service locally, execute the following command from the root of the repository:

```sh
dotnet run
```

The API will be available at `http://localhost:5172`. In Development the OpenAPI document
is served at `/openapi/v1.json` and an interactive reference at `/scalar`.
`/api/info` lists both routes only in Development. [Sample requests](NerdHub-Backend.http)
check liveness, readiness, service information and the catalog. The default
cross-origin client is Vite on port 5173. Set `BACKEND_CORS_ORIGINS` to a
comma-separated list to allow other browser origins.

### Running the Tests

```sh
dotnet test
```

The endpoint tests run the ASP.NET Core request pipeline in-process with MongoDB and
Steam test doubles. The OpenAPI coverage check requires a case for every registered API
operation. The request matrix covers anonymous callers, members, administrators, and
Discord bots. AutoFixture generates values for xUnit theories alongside explicit cases
for malformed JSON, invalid types, edge values, and business rules. No Docker or external
credentials are required.

Run just the endpoint tests with `dotnet test --filter FullyQualifiedName~Endpoints`.
The Docker end-to-end suite also exercises the real database, browser, and Discord handlers.

> **Arch/CachyOS note:** the distro `dotnet-sdk` package ships without `PrunePackageData`,
> which fails the build with `NETSDK1226`. Work around it locally with a (gitignored)
> `Directory.Build.props` setting `<AllowMissingPrunePackageData>true</AllowMissingPrunePackageData>`.
> CI uses the official SDK image and is unaffected.

## Unified Deployment and Access

The standalone `ghcr.io/thenerdshub/nerdhub-backend` package is deprecated. Use
`ghcr.io/thenerdshub/nerdhub-app` for production through the
[NerdHub-Docker setup](https://github.com/TheNerdsHub/NerdHub-Docker#fresh-production-install).

The unified app image builds from this checkout and NerdHub-Frontend through the
[NerdHub-Docker](https://github.com/TheNerdsHub/NerdHub-Docker) repository. It serves the SvelteKit build
alongside the API. The published static asset manifest supplies compressed scripts and
styles. Only the SvelteKit paths under `/_app/immutable` get a year of immutable caching.
The server supplies `/config.js` at runtime. Production Compose defaults to `latest` for the app and bot.
The browser uses `/api/catalog`, `/api/catalog/owners` and `/api/Quotes/library`. Individual quote links use `/api/Quotes/page`.
The paged endpoints return `total` for matching entries and `unfilteredTotal` for the
same collection before search and filters. Both count merged titles once or respect the
requested quote archive. Use `includeTotal=false` on subsequent pages to skip both counts.
An empty page beyond the end still returns counts for navigation.
Legacy lists at `GET /api/Games` and `GET /api/Quotes` are limited to 100 by default,
200 maximum, with admin or trusted-bot access. Unrestricted username lookup is also
privileged. Legacy list calls and job starters are logged so usage can be checked before removal.

With OIDC enabled, signed-out visitors see `ownerCount` on catalog cards, featured
games and game details. They can sort by that count and filter for two or more
owners. The owner directory, individual owner filters, playtime, player progress and
Game Night require member access. Guest results exclude account IDs, owner names,
ownership platforms and per-player activity. The server collapses alternate
accounts and merged copies before reporting counts.

Without OIDC, browsers have member and admin access, including owner information,
Game Night, quotes and administration. Use this mode only on a trusted network. Browser writes to managed
resources still need the cookie and `csrfToken` from `GET /api/session`. Send the
token in `X-CSRF-TOKEN`. The session returns `loginEnabled: false` and `user: null`.

Set `Auth__Authority`, `Auth__ClientId`, and `Auth__ClientSecret` together to enable OIDC.
Set `Auth__ProfileSettingsUrl` to the HTTPS page where users manage [profile pictures](docs/avatars.md).
The optional `picture` ID-token claim should point to an HTTPS image.
For Authentik file uploads, opt into [avatar import on sign-in](docs/avatars.md) with `Auth__ImportAuthentikAvatar=true`.
Set `Auth__AdminGroup` to `nerdhub-admins` to grant admin access to users whose OIDC ID token includes that exact group name in the `groups` claim. `Auth__AdminSubject` can also grant admin access to a single matching `sub`.
Group changes take effect when NerdHub issues a new login session. Existing sessions use the group claims they received at sign-in.
The Discord process uses `Auth__DiscordApiToken` as its bearer credential.
For HTTPS termination, set `Auth__TrustedProxy` to the immediate trusted proxy IP.
Mount `Auth__DataProtectionPath` to preserve login sessions across container rebuilds.

`GET /api/session/login?returnUrl=…` accepts an encoded local app path including
query and fragment. An invalid destination falls back to Home. Canceling at the
provider returns to that destination for retry. **My Profile → Sign Out** ends
the NerdHub session and returns home. Other applications keep their sessions.

### Member data and archive scope

`GET` and `PUT /api/profile` use the signed-in member's issuer and subject to select one
profile. Send its `revision` with changes. Handles and links stay private unless a
member opts in to sharing a platform with everyone signed in to this installation.
One signed-in administrator can link an existing Steam or Discord mapping to
their own profile or someone else's in **Admin → Accounts → Link Profiles**.
Selecting a Steam alt includes the primary and all its other alts. The same
administrator can approve optional member requests under **Review Profile Links**.

By default, the picker remembers people who sign in after this update. To list
active direct members of an Authentik group before their first visit, set
`Authentik__Token` and `Authentik__GroupId` on the API. Match
`Authentik__SubjectMode` to the OIDC provider. See [account linking, provider
setup and rollback](docs/account-linking.md) for the Docker settings and examples.

### Members who only use Discord

In **Admin → Accounts**, enter a username and Discord user ID and leave Steam ID
blank. Quotes logged under that Discord ID display the nickname, or the username
when the nickname is blank. This applies to earlier quotes, too. Edit the row
to add a Steam ID later. Only Steam accounts appear in game and sync controls.

`POST /api/Games/add-or-update-user-mapping` accepts an omitted, blank, or null
`steamId` when `discordId` is present. The admin list returns `steamId: null`
for Discord-only rows. On startup, NerdHub copies existing 17-digit mapping
keys into the indexed `steamId` field, preserving document keys and alt links.

### Alternate Steam accounts

In **Admin → Accounts**, add each Steam ID on its own row. Discord is optional.
If the player uses Discord, keep that ID on the primary. On each extra account,
choose **Link as Alt** and select the primary. After changing the group, use
**Link Profile** to reconfirm affected profile links. The
catalog and Game Night count the person once, and playtime shows the sum from
their Steam accounts under the primary name. A game owned only by an alternate
also appears when filtering by the primary owner.

Sync each Steam ID to keep both libraries current. **Unlink Alt** restores separate
ownership and playtime views using the original library data. The admin API uses
`PUT /api/Games/accounts/{steamId}/primary` with `{"primarySteamId":"76561198000000001"}`
to link an alternate, or `{"primarySteamId":null}` to unlink it.
Names alone never establish a link. Open deployments have no individual session, so personal profiles
and price subscriptions are unavailable there.

The website includes active quotes from the whole installation. Filter by a Discord server
with `guildId` or use `guildId=legacy` for quotes without a server ID. Discord commands
use the invoking server ID. Capture retries reuse the same server and
message ID. No automatic historical reassignment takes place. The optional [settings
cleanup](https://github.com/TheNerdsHub/NerdHub-Docker#quote-archive-and-optional-settings-maintenance)
archives redundant monitoring settings and creates a unique guild index.

### Quote of the day

`GET /api/Quotes/daily` draws from the whole installation. Each explicit `guildId`
(including `legacy`) gets its own independent rotation. The first request after
midnight UTC draws uniformly from active quotes that have yet to appear in the
current cycle. New quotes join the remaining pool. Once everyone has had a turn,
the next cycle avoids an immediate repeat whenever there is another option.

The current pick and the IDs already used live in `NH-Quotes.dailyRotations`.
Concurrent requests and restarts reuse the same pick. Reads always check that it
is still active and resolve the latest names. Archiving or deleting the pick
triggers a replacement on the next request. An empty pool returns HTTP 404.

For Discord, the optional [scenic poster](docs/daily-posters.md) uses this same
pick. Its bot-only endpoint renders locally and rechecks visibility and bylines
before using cached artwork. Grant **Attach Files** to enable the image.

### Quote library

The browser fetches every matching quote with `GET /api/Quotes/library`. The response
contains one `items` entry per quote, ordered `groups` with a label and zero-based
`indexes` into that array, and `unfilteredTotal`. The default grouping is by person.
The library omits Discord user IDs and edit history. A multi-person conversation
can appear in several groups without sending its text more than once.

**Edit Quotes → Manage Speaker Groups** lets admins organize speakers under
headings such as **Professors**. Grouping applies after speaker aliases and
only changes **Group By → Person**. Each conversation appears once per section
and retains every speaker credit. Membership covers past, archived and future
quotes across the installation. A speaker can belong to one group. If two
speakers belong to different groups, remove one membership before merging them.

When groups are present, the browser's `filters` response includes
`speakerGroups` with the IDs and names represented in that view. Send repeated
`speakerGroups` IDs and/or `persons` names to match any selected quotee.
Group IDs survive renames. A deleted group alone matches no quotes. Grouped
sections carry `speakerGroupId` so an individual can share the same label.
Discord continues to use individual speakers.

The tab keeps its most recent library in memory and rechecks it with
`If-None-Match` on return or focus. After checking access and the current visible
results, the API can reply with HTTP 304. The tab clears the copy when the
session changes. Keep shared proxy caching disabled for these `no-store` responses.

Signed-in members can also read `/api/Quotes/archived/library`,
`/api/Quotes/archived/page` and `/api/Quotes/archived/filters`. With sign-in disabled
these views are available to all browsers. Discord bot credentials cannot read
the archive or use the browser library routes.

`GET /api/Quotes/page` accepts `groupBy=quotedPersons`, `submitter` or `channel`.
The API groups the matches before taking a 48-card window. Each card includes
`group.label` and `group.total`. Conversations appear under each matching section.
`total` counts distinct quotes and `groupedTotal` counts all card placements. Omitting
`groupBy` keeps the flat list used by Discord. The server resolves each logger's
Discord ID to a unique account nickname or username. The original submitter is the
fallback when no unique mapping exists.

The API can reuse the ordered IDs and group labels for successive pages of a
signed-in search. The one-minute cache has a 16 MiB estimated budget and
separates logins, filter sets and archive state. It tracks quote writes, speaker
aliases, logger labels and the lifetime of the shared header snapshot. Page
content and bulk selections still use live visibility checks. Other instances
and direct database writes cannot invalidate in-process caches immediately.

The following routes use the existing admin policy. With OIDC disabled, every browser
has admin access. Enable OIDC to restrict quote editing to administrators.
Discord bot credentials cannot access these routes.

| Method and path | Purpose |
| --- | --- |
| `GET /api/Quotes/selection?person=Parker&archived=false` | Select matching IDs across all pages, including merged names. |
| `GET /api/Quotes/selection/visible?submitters=Parker&archived=false` | Return one ID for each filtered quote before grouping. The browser checks this list for changes and selects the unique quotes in expanded groups. Set `archived=true` for the archive. |
| `PUT /api/Quotes/archive` | Send `{"ids":["..."],"archived":true}` to archive or `false` to restore. The response includes the number changed. |
| `GET /api/Quotes/speakers` | Show speakers, group memberships, distinct quote counts including the archive, alias rules and a shared revision. |
| `PUT /api/Quotes/speakers` | Send `{"source":"Alex","target":"Alexander","revision":0}` with the current revision. Set `target` to `null` to undo an existing merge. A stale revision returns HTTP 409. |
| `PUT /api/Quotes/speakers/groups` | Create with `{"name":"Professors","members":["Dr. Jones"],"revision":0}` using the current revision. Include the group `id` to rename or replace its membership. |
| `DELETE /api/Quotes/speakers/groups/{id}?revision=1` | Delete a group using the current revision. Speakers return to their own sections. |
| `GET /api/Quotes/{id}/speakers` | Read one quote's original and resolved speakers, text, archive status and revision numbers. |
| `POST /api/Quotes/{id}/speakers/preview` | Review a correction to this quote. Check exact dialogue prefixes and ambiguous lines before confirming. |
| `PATCH /api/Quotes/{id}/speakers` | Send the preview token and quote revision. The server stores the corrected speakers, confirmed text and audit entry in one write. An expired preview or changed quote requires a fresh review. |
| `POST /api/Quotes/selection/speakers` | Supply `ids` and `archived` to get the stored speaker names, counts and a selection token. |
| `POST /api/Quotes/selection/speakers/preview` | Supply `selection`, `source`, `target` and `updateDialogue`. Review the counts and the first ten matching quotes. |
| `POST /api/Quotes/selection/speakers/page` | Supply the preview `token` and a one-based `page` for more examples. |
| `PATCH /api/Quotes/selection/speakers` | Confirm the preview `token` within ten minutes on the same process. Changes to the selection or alias revision require a new review. |

In **Edit Quotes → Reassign Selected**, replacing `Me` with `Bailey` changes only
that exact, case-sensitive stored name in the selected quotes. A shared quote
keeps Charlie and its original submitter. Updating matching dialogue labels is
optional. Each write checks for competing edits and records an audit entry.
Review the reported count if some quotes changed during the save.

Archive writes change only the visibility flag. Older documents without the flag
remain active. Random and daily selections always check visibility, even for a saved
daily pick. Retrying an archived Discord message returns HTTP 200 with an empty body
and leaves the archive intact. Speaker rules live in `NH-Quotes.speaker-aliases` and
apply to past and future entries without rewriting their content or attribution.

## Manual Games and Covers

Open **Edit Game** on a game page to correct a specific edition. The
[field inventory and API guide](docs/game-editor.md) covers overrides, restoring
provider defaults, search aliases, artwork slots and conflict handling.
See [wide artwork](docs/wide-artwork.md) for the read-only IGDB review and
[Storefronts](docs/storefronts/README.md) for phone and desktop comparisons.

Every signed-in member can use **Games → Add Game** (`/games/add`). Select a
Steam or configured IGDB result, or enter a manual title and platform. **Did you
mean?** checks aliases, similar spellings, existing editions and provider IDs.
The server rechecks for duplicate IDs or an identical normalized manual title
and platform when saving. **Add me as an owner** starts checked. The form shows
the verified primary Steam account or the name other members will see. Clear
it to submit without ownership. Guests on OIDC-enabled sites cannot submit.

`GET /api/Games/submissions` returns the submitter preview and provider availability.
Use `/submissions/search` and `/submissions/suggestions` under `/api/Games` for
provider and catalog searches respectively. `POST /api/Games/submissions` accepts
multipart data for a new record, including `addMe` and the preview's `ownerRevision`
as `expectedOwner`. Members cannot modify an existing title or assign other owners.

Under **Admin → Games → Add Game**, enter a title and platform. A description, cover, and owners are
optional. An owner may be a linked account or a name recorded for that entry, with an
optional playtime in minutes. Manual games use their MongoDB ObjectId in the detail URL
and appear in the catalog when unpriced Steam games are hidden.

Adding to a matching record preserves previously named owners and their playtime.
Submit `expectedRevision` from the last `editRevision` when saving a title, detail or
Party Play change. Stale edits return HTTP 409. Use `removeNamedOwners` for explicit
name removals. A merged title keeps its imported and edition-specific ownership.

On a game page, use **Edit Game → Additional Owners** to link an account to a
store or console. Add one row per platform. Removing a row preserves copies from
library imports and the original game record. **Playtime Statistics** shows the
ownership platforms for each player. **Game Notes** appears when notes have text.

`POST /api/Games/by-id/{id}/details` accepts an optional `ownerLinks` array of
`{ "steamId": "76561198000000001", "platform": "Epic Games Store" }` objects.
Omit the array to leave existing links alone, or send `[]` to clear all editor
links. The member game detail response includes `ownerPlatforms` by account across
merged editions. `GET /api/Games/{appId}/playtime` returns the same mapping as
`owner_platforms`. `ownedBy.steamId` lists each linked person by their primary Steam ID.

The API accepts still JPEG, PNG, and WebP covers up to 8 MiB, then stores a resized WebP
in the game document. The cover is part of the existing MongoDB volume and backup. The
public cover response is cacheable for 24 hours.

Steam sync stores the original media URLs and description HTML. Cover images can use
AVIF conversion when the frontend has an imgproxy URL configured. Description media
loads from its original URLs.

## Platforms and Stores

Use **Admin → Platforms & Stores** to review imports and configure names, aliases,
profile fields, supported systems and storefront rules. See the [migration and
review guide](docs/platforms-and-stores.md) for first startup, scanning older
CSVs without changing ownership, and the Discord registration step.

## Playnite Imports

In Playnite's Library Exporter Advanced add-on, export an English CSV with **Name**,
**Sources** and **Game Id**. **Platforms** and **Time Played** are optional. In NerdHub, open **Admin → Imports → Playnite Import**, choose the linked account whose library you exported, and
upload the file. Upload a fresh export to add newly listed games. Imports add owners
and update Playnite-sourced titles and platforms. The import report counts skipped
rows separately by repeated store ID, missing source or game ID, and blocked Steam app.

Playnite exports **Time Played** in seconds. NerdHub saves whole minutes per
owner and game. A new import replaces that owner's previous Playnite total. When
Steam reports a total for the same owner, NerdHub uses Steam's total, including
zero. A manually entered total takes priority over both.

Exact IDs match existing records. If a new ID has a matching or near-matching
title in the catalog or the same export, NerdHub skips it and shows it under
**Possible Duplicates**. Check the games that really are separate and choose
**Import Checked Games Separately**. When two new rows match, the Steam row
is considered first. The review displays up to 100 rows per import.

For the same game, manually supplied fields take priority over Steam data, and
direct Steam data takes priority over Playnite. **Match an Imported Game** in
**Add Game** accepts a NerdHub game ID or a source and game ID. Steam uses its app
ID. Non-Steam games use the source and game ID from the CSV.

Review changes in **Admin → Imports → Library Changes** or `/api/library-reviews`.
Playnite can add copies. Only complete, nonempty Steam lists can flag missing ones.
Failed, filtered, private, partial and empty results never remove ownership. Keep Copy
acknowledges a flag and preserves the game. A returning copy clears that decision.

## Merging Games

**Admin → Games → Merge Suggestions** scans the current catalog, including entries from
earlier uploads. It suggests matches based on titles, known platform suffixes, and
similar cross-store names. Pick the title to keep and merge a match or select multiple
matches to review together. **Keep Separate** remembers the decision on future scans.
The review list shows the full suggestion count. Change how many suggestions appear
per page or jump directly to a page.

**Mods Only** shows likely mod and base-game pairs. Review the Steam or IGDB
parent, configured mod name or explicit title evidence. Ambiguous parents
are skipped. A regular IGDB storefront refresh can fill in older links.
**Configure Party Play** edits the identified base edition and keeps both
catalog entries. Use **Review Merge** separately to combine the entries,
or **Keep Separate** for a standalone game. Mod pairs require individual review.

In **Admin → Games → Manage Games**, search for the title to keep and select **Keep for
Merge**. Find the other entry by name or app ID and select **Merge Into Selected
Game**. The catalog shows the selected title, and searches for the other edition
lead to it. Linked accounts are counted once as owners and their recorded playtime
is added across the merged entries.

NerdHub keeps each edition's original store ID and saved data. Steam and Playnite
continue to update those editions. Later imports still appear under the merged
title. Review the affected editions, owners, playtime and stores before committing.
**Merge History** retains the last 100 new merges. Undo restores the prior grouping,
including two previously merged groups. Undo newer merges involving the same editions
first. Settings saved on a specific edition stay with it across undo.

## Party Play and game nights

Confirm each edition in **Admin → Games → Party Play** or **Manage Games → Party Settings**.
Use **Reviewed Games** to find a previously confirmed title, or open its details and choose **Edit Party Play**.
Choose solo, native, mod-only or both. Set the player and copy requirements, connection,
store compatibility and edition list for each mode. New mods have their own minimum
and maximum, name, installer choice and optional version and HTTPS setup link.
An older mod without a minimum starts one player above its native maximum. Mark
Unreviewed retires that edition's confirmed mode. Saving a secondary edition uses
its own `expectedRevision` and the current title’s `expectedRootId`.

Use **Add Native Mode** for additional player ranges or connections on the same
edition. Same-system play, LAN, Remote Play, and online can each have their own
copy and compatibility rules. LAN also includes local wireless. The catalog shows
one card per title.

**Compatible Stores** applies separately to native and modded play. Leave it blank to
match copies from a single store at a time. One store limits that mode to the listed store.
Listing multiple distinct stores confirms crossplay between them. Also select **Compatible
Editions** to pool owners of merged entries. Configured aliases, such as
`Epic` and `Epic Games Store` in the initial registry, resolve to the same store.
Console generations and unknown names remain separate unless explicitly listed.

**Add Free Version** records free access for a specific mode and platform. For example,
to support a paid PC version and an ad-supported mobile version with a paid upgrade,
leave the PC store price intact and add this to the native profile if crossplay is confirmed.

```json
{
  "minPlayers": 2,
  "maxPlayers": 8,
  "singleCopy": false,
  "stores": ["Steam", "Google Play"],
  "freeVersions": [
    { "store": "Google Play", "withAds": true, "adFreePrice": "1.99 USD", "systems": [] }
  ]
}
```

The ad-free price is an optional display label entered by an admin. These settings
never change ownership, store prices or wishlist alerts. A store filter limits free
access to the matching store. Check desktop systems only when the free version supports
them. A mod needs its own free versions, independent of the native profile.

`POST /api/party/plan` and `POST /api/game-lookup/shared` share the same planner.
They select a mode, check the party against actual copies, then rank and collapse
titles before paging. The default is zero purchases and verified mods are included.
Use `allowUnknown` for mixed-store matches without confirmed cross-play.
The web planner sends `status` as `both` (confirmed first), `confirmed` or
`unverified` before paging and shortlist validation. Requiring or excluding
mods forces confirmed matches. An omitted status preserves the older
`includeUnverified` behavior. The planner sends no OS restrictions. Existing
API callers can still request `systems`. The optional `checkPicks` list
rechecks up to five draft entries from any page without sharing them.
Use `includeUnverified` with the default mod setting on older clients to see unreviewed titles
when enough players own the same edition. These results carry no player limits
and never override an explicit solo decision. In-person plans can include LAN and
local modes. A Multiplayer tag helps prioritize review. It cannot qualify a game by
itself. Members can propose changes at `POST /api/party/suggestions`. Admins publish
the changes and resolve reports. `POST /api/party/shortlists` rechecks up to five picks
and replaces the group shortlist. Members and Discord read it with
`GET /api/party/shortlists`. It has no expiry and omits roster identities.

## Brackets

**Before upgrading an existing site**, check the [saved picks migration guide](docs/bracket-identity.md).
Personal sheets use the account identifier and sign-in provider. Stop old
writers before enabling the new app. A bracket with unverified legacy entries
keeps its results and standings but pauses signed-in picks until the original
issuer is verified. Browser-only picks retain their existing cookie.

Use **Brackets** to delete a saved master bracket or custom template. Deleting
a master also removes its personal picks. Built-in templates remain available.
`DELETE /api/brackets/{id}` requires a browser session with a CSRF token and,
when OIDC is enabled, administrator access. The Discord bot cannot delete brackets.

Set `discordEnabled` on a master to make it available to the installation’s bot.
Existing brackets linked by server ID retain their original scope.

New events can specify a future `pickDeadline`. Picks close and winner entry opens
at that instant. Earlier events without a deadline stay casual. The standings endpoint
awards one point per correct decided match and gives equal scores equal rank.
Corrections recompute results and record previous winners, including downstream
matches that were cleared. The board uses a conditional GET with an ETag for its
revision and lock state. Personal picks remain private.

## Steam and Update APIs

Within one app process, `SteamHttp` admits a request immediately when idle,
then spaces starts at least one second apart across operations and retries.
Up to three slow requests can overlap. Concurrent jobs can spend longer queued.
Library reconciliation indexes the run’s copies and observations by account
before comparing complete library responses.

Both Steam Store requests use `Steam__StoreCountry` and `Steam__StoreCurrency`
(`us` and `USD` by default). The app stores Steam's original amounts, regional scope and
observation time. A failed lookup keeps the last known amount with stale status.
Legacy prices without an observation stay unverified until a successful price refresh.

`POST /api/update-jobs` accepts a `kind` such as `libraries`, `prices`, `metadata` or `wishlists`.
It returns `202 Accepted` and a status URL. Poll that URL for progress, terminal
status and the result. Identical active requests share one job. Existing game
and update routes remain available for older clients.

**Admin → Maintenance → Run History** uses `GET /api/update-jobs`. Completed jobs
in `NH-Games.updateJobs` expire after 30 days. Use `POST /api/update-jobs/{operationId}/cancel`
to request a stop, or `POST /api/update-jobs/{operationId}/retry` for a failed,
partial or cancelled job. Recovery targets failed items where the result identifies
them. Workers compare an attempt ID on each renewal and stop on lost ownership or
repeated renewal failures. Interruption can replay work, so writes must be idempotent.

Under **Admin → Schedules**, admins can schedule Steam library imports,
price updates, game details refreshes, and wishlist syncs. Tasks can run once, at
hourly intervals, daily, or weekly. Price schedules default to every six hours at
3 AM, 9 AM, 3 PM, and 9 PM in the browser's time zone. Each schedule keeps its
original time zone. Recurring runs keep their local times through clock changes.
A time skipped by a clock change is skipped for that occurrence.

Schedules are stored in MongoDB and run through the existing update queue. After
downtime or a pause, an overdue schedule queues one run and resumes its cadence.
Pausing or deleting a schedule controls future runs. An update already queued
continues. The admin console shows the next run and the most recent run's status.
Playnite imports require the library owner's CSV upload.

On **Wishlists**, an administrator can sync all linked Steam accounts. NerdHub
stores a snapshot whenever Steam returns a list. If Steam withholds the list,
NerdHub marks it unavailable and hides the saved items until Steam returns a
list again. Steam game pages load achievement definitions for the game. Members
see progress only for linked owners of that Steam app, including players with
zero unlocks. Only those owners can appear under **Players with Unavailable
Progress**. Editor links use the platform registry’s Steam identity, including
reviewed aliases. Library imports preserve their original source. A different
edition in the same merged title cannot confer progress for this Steam app.
Definitions are cached for one day and visible progress for ten minutes.

An edition needs a nonempty achievement list to show the panel. The browser defers
player progress until the panel approaches the viewport or a member follows its link.

`GET /api/wishlist-deals` compares synced wishlists and the exact editions' stored
offers. Linked alternate accounts count once per title under the primary
player’s name. Individual account views stay separate. Freshness uses the oldest
contributing account sync time. Alert checks ask MongoDB for only the requested
wishlist items. Wishlist sync updates interest and sync times only. The sale filter uses
the same regional, current observations as the catalog regardless of their age.
Expired and last-known prices are labeled and excluded from sale results.

### Price alerts

**Wishlists → Price Alerts → My Price Alerts** is a private history of the
member’s latest 100 matches. **Enable Price Alerts** turns on new matches.
`GET` and `PUT /api/wishlist-deals/alerts` read and update up to 50 targets
in Steam hundredths for the configured country and currency. NerdHub checks on
save and every ten minutes, observing local quiet hours. Delivery requires an offer
observed within 48 hours from Steam or a store explicitly listed as compatible with
Steam in one native mode, including additional modes. Separate modes and mods
cannot establish a pairing. The game must still appear on a synced wishlist.
New observations alone do not generate repeat matches.
Region changes pause delivery.

**Send Discord DMs** is off by default. [Link Discord](docs/account-linking.md)
first. The member must save `discordDm` with the current
`discordLinkRevision`. The API resolves the recipient from the verified account.
Only new matches can be sent. Quiet hours apply to both destinations. To stop
DMs even during a region change, use `DELETE /api/wishlist-deals/alerts/discord`.
Disconnecting, revocation or a Discord block stops DMs and retains web alerts.
A message already sent to Discord cannot be recalled.

The bot calls `POST /api/wishlist-deals/alerts/discord/claim` with the shared bot
credential. The API rechecks the link, consent and current offers and leases
one digest for 90 seconds. `POST /api/wishlist-deals/alerts/discord/complete`
accepts its single-use `token` and an `outcome` of `sent`, `retry` or `blocked`.
Retries reuse the same message nonce for up to three attempts. The bot never
falls back to a public channel. Website matches remain available if the bot is down.

Wishlist and achievement requests use the server’s `BACKEND_STEAM_API_KEY`.
Steam still decides what the key can see. A Friends Only account appears with
progress or a wishlist only when Steam returns it for that key.

Admins can review failed Steam lookups after library syncs, pending metadata
refreshes and price updates. While a finished result is available,
`POST /api/update-jobs/{operationId}/blacklist` accepts a JSON array of IDs
from `storeLookupFailures`. Only an explicit Steam `success: false` for an
individual App ID qualifies. This can be temporary. Check the store links
before selecting an ID. Timeouts, missing entries, malformed replies and
unexpected currencies do not qualify. Library syncs keep all failed metadata
requests in `failedToFetchGameDetails` for retries. Run a fresh update to use
bulk review if an older result lacks `storeLookupFailures`.

Use `GET /api/Games/blacklist` to list sorted IDs and `POST /api/Games/blacklist`
with a single positive JSON integer to add a verified ID manually. Both addition
routes return counts for `added` and `alreadyListed`. The bulk route rejects
the entire selection if any ID is ineligible.

Library syncs, catalog detail refreshes and price updates skip blacklisted IDs.
Existing games and their saved prices remain in the database. Price results
include `skippedDueToBlacklist` in the skipped count. Removing an ID with
`DELETE /api/Games/blacklist/{appId}` returns 204 even if already absent.
The next update can retry the game.

The Discord bot's bounded game queries live under `/api/game-lookup`.
`/api/Version` reports the deployed app build from local metadata.
`/api/Version/health` checks process liveness, and `/api/Version/ready` checks MongoDB.
