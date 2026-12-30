# Editing a game

Open the game, choose **Edit Game**, then check **Edition to Edit**. The record line gives the exact document ID, current revision and provider when known. The main entry supplies the combined title and card. A merged sibling retains its own metadata, links, artwork, copies and Party Play settings. Opening a sibling starts on that record. Switching editions asks before discarding a draft.

The editor opens on **Basic Information**. Select a heading to change that section, or use **Collapse All** and **Expand All** to fold or reveal every section. The draft, selected images and edition stay in place. **Save Changes** and **Cancel** sit at the bottom, after **Provider Match** and **Related Settings**. Saving an invalid field opens its section for correction.

Open **Related Settings** for **Edit Party Play**, **Platforms & Stores** and the game management tools. Use **Admin → Maintenance** for game metadata refreshes.

## Saving and restoring

- The editor sends only changed controls. Cancel discards the draft. A manual override takes priority over Steam, Playnite, IGDB and store discovery. Clearing an optional field explicitly keeps it empty on subsequent refreshes.
- The saved source appears next to the control. Older data can have no source record. NerdHub marks this as **Source unrecorded** and keeps the old value for a first override. **Restore** shows the saved default, applies it on Save Changes and resumes provider updates for that field alone. A fresh eligible sync updates the saved default while the manual value stays visible. An older manual override may have no restorable default until a provider supplies one.
- Example — clear Summary and change Developers, then run a Steam metadata refresh. The summary remains empty and the corrected credits stay in place. **Restore Summary** and **Save Changes** bring back the latest Steam summary. The developer correction remains.
- **Search Aliases** and **Game Notes** are local to the edition. Notes are public. Neither is overwritten by a provider. An alias such as `L4D2` helps visitors find a game without changing its title. Catalog search also checks aliases of merged entries and returns each matching title once. Numeric searches still prioritize an exact Steam app ID.
- Use **Platforms & Stores** to resolve unknown spellings and control names by context. A platform describes where the edition runs. A library source identifies the import. A storefront requires listing evidence. A change to a displayed source leaves the original import key and existing copies intact. See [platforms and stores](platforms-and-stores.md) and [storefront examples](storefronts/README.md).
- **Store Links** keeps the chosen store ID when the display name or platform changes. Select both Microsoft Store and Xbox only if you have distinct product links for both. An edited link takes precedence over a provider's deal URL in that row. Steam editions always use their exact app link. Price, expiry and eligibility still come from catalog observations.

## Store Links

- Use **Refresh This Edition** for a saved IGDB match. To add a missing link, choose **Find Missing Links**, verify the actual product and choose **Add to Draft**. Check related ports, editions and title matches especially carefully. Save the draft to keep your choice.
- **Edit Link** creates a manual correction. **Use IGDB** resumes discovery for that store. **Hide** or removing a saved link keeps that seller excluded. Restore one hidden seller or use **Restore Store Links** to clear all manual links and exclusions.
- To edit links through the API, send `storefronts` with only the complete set of manual name/URL pairs, plus `excludedStoreIds` with all excluded store IDs. Preserve `expectedRevision` and the selected root. A legacy empty list without an exclusion array continues to suppress automatic links. The saved defaults are available through the admin editor.
- For an admin-only, read-only review, use `GET /api/Games/by-id/{id}/store-suggestions?expectedRevision=…` with an optional `title`. Suggestions do not relink the IGDB game. See [store discovery](storefronts/README.md) for batch updates.

## Sources and validation

| Input | Rules |
| --- | --- |
| Game title, platform and library source | The title is required and allows 200 characters. Platform and source allow 80 each. Single-line values reject control characters. |
| Search aliases | One per line, up to 32 of 200 characters. Blank lines are skipped. Matching and deduplication ignore case. Two distinct titles can use the same alias. |
| Summary, detailed description, about, notes and languages | Limits are 4,000, 50,000, 50,000, 12,000 and 12,000 characters respectively. Rich descriptions and requirements pass through the browser’s HTML sanitizer. |
| Developers, publishers, genres and categories | Up to 64 names of 160 characters per field. Enter one per line. Duplicates ignore case. Editing labels replaces the list. Unchanged tags retain provider IDs. |
| Release date, controller support | Use a real calendar date in `YYYY-MM-DD` format or leave blank. Coming Soon is independent. Existing provider date strings can stay untouched. Choose full, partial or unspecified controller support. |
| Systems and requirements | Select configured supported systems by stable ID. Minimum and recommended text allow 12,000 characters each for the three requirement structures supported by the provider. |
| Website and product links | Full HTTPS URLs, no credentials, up to 2,048 characters. Up to 40 distinct configured stores. Use an edition-specific product page. Each store has its own correction or exclusion. Steam app links, price observations and provider product identifiers remain separate. |
| Ownership | Add one row per linked account and platform, up to 100. Removing an additional row leaves imported copies intact. Removing a named owner removes that entry’s recorded minutes. |
| Artwork | Still JPEG, PNG or WebP, up to 8 MiB, 8,192 pixels per side and 24 megapixels per slot. The server checks the decoded image, corrects orientation, scales to at most 1,280 pixels on the longest side and stores WebP. A failed upload or provider lookup preserves the whole saved record. |

Save or discard outstanding edits before **Provider Match**. Select the exact edition. Search IGDB by ID or title and compare the year, platforms and products.

- On a Steam edition, **Match by Steam App ID** automatically saves a unique, corroborated product. A manual choice always needs a preview. Only the IGDB identity, type, parent, platforms and automatic store information change. Steam still supplies details and artwork. Confirm a correction to resolve a provider disagreement. See [Steam matching and review](metadata-flow.md#steam-matching-and-review).
- On a non-Steam edition the initial match fills gaps and refreshes listings. A replacement updates eligible details, keeps overrides and retains the existing image if IGDB has no replacement. A changed IGDB ID or a verified product replacement invalidates the old ITAD match and prices.
- **Metadata Review** also lets an admin add Steam to an IGDB game. A different verified Steam product must be resolved first. **Manage Games** and **Merge History** handle grouping and undo separately.

**Artwork** offers separate header and portrait choices. Search IGDB alternatives by source, ID or dimensions. Compare the original and pending choice before saving. Remove keeps that slot empty. Restore goes back to the latest saved default. Upload works without a provider key. Older binary uploads are treated as manual even if their override flag is missing. The [artwork review](wide-artwork.md) documents the card crop, dry run and optional [SteamGridDB picker](wide-artwork.md#optional-steamgriddb-source). The card and detail header share a 460 × 215 shape. The portrait appears in Game Details. SteamGridDB Heroes can fill the header slot. Choose **Find Headers** and switch between **Horizontal Grids** and **Heroes**. The editor switches to Heroes automatically if no horizontal grids or further pages are available.

## Field inventory

Every property in the [public detail response](../Models/GameDetailResponse.cs) has a destination below. The editor reads the underlying edition before account collapsing or title aggregation. Public views can show combined owners, tags and systems.

| Detail fields | Where they change |
| --- | --- |
| `id`, `appid`, `type`, `matchedAppId`, `matchedEditionId`, `editions` | Identity, provider type and merge membership. Use Add Game, Metadata Review and merge tools. Matched IDs reflect the requested edition. |
| `editRevision`, `lastModifiedTime` | Server concurrency and change tracking. Read-only. |
| `name`, `searchAliases`, `platformName`, `librarySource`, `shortDescription`, `notes` | Main editor controls. |
| `detailedDescription`, `aboutTheGame`, `developers`, `publishers`, `genres`, `categories`, `releaseDate`, `website` | Descriptions, Credits & Tags. |
| `platforms`, `supportedLanguages`, `controllerSupport`, `pcRequirements`, `macRequirements`, `linuxRequirements` | Systems & Requirements. |
| `headerImage`, `portraitImage` | Artwork. A saved upload or SteamGridDB choice uses a versioned local URL. |
| `headerCredit`, `portraitCredit` | Read-only source, image ID, creator and stored dimensions. SteamGridDB Heroes carry `steamGridType: "hero"`. Older SteamGridDB credits link to grids. |
| `igdbId`, `itadId`, `storefronts`, `listings`, `availability` | Provider Match, ITAD reconciliation and Store Links. Listings join verified links with price observations for the selected edition. |
| `ownerLinks`, `manualOwners`, `editableManualOwners` | Additional Owners and Named Owners. Add Game can add named owners with playtime. |
| `ownedBy`, `ownerPlatforms`, `ownerCount` | Derived from imported copies, account mappings, named owners and additional links after merging. The count is public. |
| `playtimeByUser`, `totalPlaytimeMinutes`, `totalPlaytimeFormatted`, `lastPlayedDate`, `lastPlayedDateFormatted` | Steam sync, Playnite import and recorded ownership minutes. Totals and display strings are calculated. Individual activity requires member access. |
| `partyPlay` | Edit Party Play on the selected edition, with its own revision check. |
| `isFree`, `priceOverview`, `priceObservation`, `usPrices`, `steamOffer`, `bestOffer` | Catalog price updates and regional comparisons. The game editor cannot create a price observation or trigger an alert by typing a price. |
| `dlc`, `fullGame`, `demos`, `packages`, `packageGroups` | Provider catalog relationships and purchase packages. Keep provider identifiers intact. |
| `capsuleImage`, `capsuleImagev5`, `screenshots`, `movies`, `background`, `backgroundRaw` | Original provider media, refreshed by the provider workflow. The editable display slots are independent. |
| `requiredAge`, `legalNotice`, `extUserAccountNotice`, `supportInfo`, `contentDescriptors`, `ratings` | Provider notices, age guidance, support and rating information. Display as supplied. |
| `metacritic`, `recommendations`, `achievements` | Third-party scores, community totals and Steam achievement data. Player progress uses a separate authenticated request. |

## API and verification

1. As an admin, load `GET /api/Games/by-id/{id}/editor`. Read `edition.editRevision`, `rootId`, `manualFields`, `sources`, `defaults`, `headerArt` and `portraitArt`. The `igdbEnabled` and `steamGridDbEnabled` flags control the provider pickers. The response excludes image bytes. The public detail endpoint excludes the override state and defaults.
2. Send `POST /api/Games/by-id/{id}/details` with the browser CSRF token and `expectedRevision`. Include `expectedRootId` for a merged sibling. Missing fields mean no change. Send empty strings or arrays to clear optional values, and `restoreFields` with the stored field names to resume sync. For example, `{"expectedRevision":4,"restoreFields":["shortDescription"],"developers":["North Star"]}` restores the summary and overrides the credits in one write.
3. Use `header` or `portrait` with `action` set to `upload` and base64 `upload`, `select` with the linked `igdbId` and validated `imageId`, `steamgriddb` with the reviewed `previewToken` as `imageId`, or `remove`. The complete JSON request limit is 24 MiB. Restoration uses `headerImage` or `portraitImage` in `restoreFields`. A field cannot be edited and restored together.
4. For a Steam edition or a replacement, send the exact IGDB ID and expected revision and root to `POST /api/Games/metadata/by-id/{id}/igdb-preview`. Confirm the same ID and returned `previewToken` at `POST /api/Games/metadata/by-id/{id}/igdb`. The preview is bound to the actor, edition, merge root, previous match and configuration revision for ten minutes on the same API process. A restart, stale edit or second confirmation requires a fresh preview. An unlinked non-Steam record can still receive an initial match through the existing review queue. The direct route rejects Steam editions without a preview.
5. A successful edit invalidates the catalog. A stale or moved edition returns 409. The open draft stays visible until the editor discards it. To repeat the fixture checks in NerdHub-Docker, run `./tests/e2e/run.sh editor.spec.mjs aliases.spec.mjs` and `./tests/e2e/run.sh --igdb`. These exercise admin writes, provider refresh and failure, canceled changes, independent restores, mobile images, competing edits, sibling switches, merge undo, Discord lookup and another open tab.
