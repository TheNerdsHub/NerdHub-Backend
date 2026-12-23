# NerdHub-Backend

This repository contains the .NET 10 backend for the NerdHub application. It serves as a RESTful API for managing game data, user information, and application versioning.

## Features

- **Game Management**: Endpoints for fetching and managing game details.
- **Steam Integration**: Integrates with the Steam Web API to retrieve comprehensive game information.
- **Data Storage**: Uses MongoDB to store game data and user mappings.
- **Versioning**: An endpoint to check the current version of the API.

## Key Files

- `Controllers/GamesController.cs`: Manages all game-related API endpoints.
- `Services/SteamService.cs`: Handles all interactions with the Steam Web API.
- `Models/GameDetails.cs`: The persisted game document and the shape served to clients.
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

This shape exists so non-Steam titles can be added without a second collection, and so a
game owned by different people on different stores stays a single document — the Discord
`/sharedgame` command and playtime aggregation both depend on that.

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

## Getting Started

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- A running MongoDB instance
- A Steam Web API Key

### Configuration

1.  Create a `.env` file in the root of the project.
2.  Add the following environment variables to the `.env` file:
    ```
    BACKEND_MONGO_URI="mongodb://root:root@localhost:27017/"
    BACKEND_STEAM_API_KEY="your-steam-api-key"
    BACKEND_CORS_ORIGINS="http://localhost:3000,http://localhost:5173"
    VERSION="dev-prerelease"
    ```

### US storefront prices

Use **Admin → Game Catalog Updates → Backfill ITAD IDs** or post `{"kind":"itad-backfill"}` to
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

### IGDB Metadata

The admin console lists catalog games without a metadata provider and flags entries waiting
for a Steam metadata sync. For non-Steam games, search IGDB from the queue and choose a
match. NerdHub stores the IGDB ID and fills available descriptions, covers, genres, release dates,
developers, and publishers. Existing descriptions and covers take priority.

Register a [Twitch developer application](https://api-docs.igdb.com/#getting-started) and set
`Igdb__ClientId` and `Igdb__ClientSecret` in the backend environment. The queue is available
without credentials. For Compose, use `IGDB_CLIENT_ID` and `IGDB_CLIENT_SECRET` instead.

### Running Locally

To run the backend service locally, execute the following command from the root of the repository:

```sh
dotnet run
```

The API will be available at `http://localhost:5172`. In Development the OpenAPI document
is served at `/openapi/v1.json` and an interactive reference at `/scalar`.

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
alongside the API. The original game endpoints remain available for the Discord bot.
The web library uses `/api/catalog`, and the quote archive uses `/api/Quotes/page`.

Without OIDC, everyone who can reach the application has access to quotes and
administration. Use this mode only on a trusted network. Browser writes to managed
resources still need the cookie and `csrfToken` from `GET /api/session`. Send the
token in `X-CSRF-TOKEN`. The session returns `loginEnabled: false` and `user: null`.

Set `Auth__Authority`, `Auth__ClientId`, and `Auth__ClientSecret` together to enable OIDC.
Set `Auth__AdminSubject` to the authenticated administrator's `sub` claim.
The Discord process uses `Auth__DiscordApiToken` as its bearer credential.
For HTTPS termination, set `Auth__TrustedProxy` to the immediate trusted proxy IP.
Mount `Auth__DataProtectionPath` to preserve login sessions across container rebuilds.

Background library, price, and metadata requests create jobs in `NH-Games.updateJobs`.
A worker can reclaim unfinished work when its lease expires. Jobs retry from the
beginning after an interruption, and completed results expire after six hours.

## Manual Games and Covers

Under Admin → Add Game, enter a title and platform. A description, cover, and owners are
optional. An owner may be a linked account or a name recorded for that entry, with an
optional playtime in minutes. Manual games use their MongoDB ObjectId in the detail URL
and appear in the catalog when unpriced Steam games are hidden.

The API accepts still JPEG, PNG, and WebP covers up to 8 MiB, then stores a resized WebP
in the game document. The cover is part of the existing MongoDB volume and backup. The
public cover response is cacheable for 24 hours.

Steam sync stores the original media URLs and description HTML. Cover images can use
AVIF conversion when the frontend has an imgproxy URL configured. Description media
loads from its original URLs.

## Playnite Imports

In Playnite's Library Exporter Advanced add-on, export an English CSV with **Name**,
**Sources** and **Game Id**. **Platforms** and **Time Played** are optional. In NerdHub, open **Admin →
Import Playnite Library**, choose the linked account whose library you exported, and
upload the file. Upload a fresh export to add newly listed games. Imports add owners
and update Playnite-sourced titles and platforms. The import report counts skipped
rows separately by repeated store ID, missing source or game ID, and blocked Steam app.

Playnite exports **Time Played** in seconds. NerdHub saves whole minutes per
owner and game. A new import replaces that owner's previous Playnite total. When
Steam reports a total for the same owner, NerdHub uses Steam's total, including
zero. A manually entered total takes priority over both.

Exact IDs match existing records. If a new ID has a matching or near-matching
title in the catalog or the same export, NerdHub skips it and shows it under
**Possible duplicates**. Check the games that really are separate and choose
**Import checked games separately**. When two new rows match, the Steam row
is considered first. The review displays up to 100 rows per import.

For the same game, manually supplied fields take priority over Steam data, and
direct Steam data takes priority over Playnite. **Match an imported game** in
**Add Game** accepts a NerdHub game ID or a source and game ID. Steam uses its app
ID. Non-Steam games use the source and game ID from the CSV.

## Merging Games

**Admin → Likely Duplicate Games** scans the current catalog, including entries from
earlier uploads. It suggests matches based on titles, known platform suffixes, and
similar cross-store names. Pick the title to keep and merge a match or select multiple
matches to review together. **Keep separate** remembers the decision on future scans.
The review list shows the full suggestion count. Change how many suggestions appear
per page or jump directly to a page.

In **Admin → Manage Games**, search for the title to keep and select **Keep for
merge**. Find the other entry by name or app ID and select **Merge into selected
game**. The catalog shows the selected title, and searches for the other edition
lead to it. Linked accounts are counted once as owners and their recorded playtime
is added across the merged entries.

NerdHub keeps each edition's original store ID and saved data. Steam and Playnite
continue to update those editions. Later imports still appear under the merged
title.

## Steam and Update APIs

Both Steam Store requests use `Steam__StoreCountry` and `Steam__StoreCurrency`
(`us` and `USD` by default). The app stores Steam's original amounts, regional scope and
observation time. A failed lookup keeps the last known amount with stale status.
Legacy prices without an observation stay unverified until a successful price refresh.

`POST /api/update-jobs` accepts `kind` (`libraries`, `prices`, `metadata`, or `wishlists`).
It returns `202 Accepted` and a status URL. Poll that URL for progress, terminal
status and the result. Identical active requests share one job. Existing game
and update routes remain available for older clients.

Under **Admin Console → Scheduled Tasks**, admins can schedule Steam library imports,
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
list again. Steam game pages load achievement definitions for the game and
show each linked player’s unlocks and completion to members. Definitions are
cached for one day, and visible player progress for ten minutes.

Wishlist and achievement requests use the server’s `BACKEND_STEAM_API_KEY`.
Steam still decides what the key can see. A Friends Only account appears with
progress or a wishlist only when Steam returns it for that key.

Admins can review failed lookups after library syncs and price updates.
While a finished result is available, `POST /api/update-jobs/{operationId}/blacklist`
accepts a JSON array of IDs from `failedToFetchGameDetails` for libraries or
`storeLookupFailures` for prices. Only an explicit Steam `success: false` for
an individual App ID qualifies for price review. This can be temporary. Check
the store links before adding an ID. Failed requests, missing entries, malformed
prices and unexpected currencies do not qualify. Older pricing jobs lack this
distinction and require a fresh price update to use bulk review.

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
