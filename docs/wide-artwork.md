# Wide game artwork

**Keep an admin’s selection, then a working Steam header.** For an exact IGDB match, prefer wide artwork, then a suitable screenshot, then a contained cover. Use the placeholder if none is available. Preserve an unknown source until a reviewer can identify it. Treat the header and portrait cover as separate choices on the exact edition.

## What the card shows

[Valve’s Library Header](https://partner.steamgames.com/doc/store/assets/libraryassets) is 920 × 430, twice the detail view’s 460 × 215. The 3840 × 1240 Library Hero would lose about 31% of its width to a centered crop. A portrait capsule belongs in a different slot. The [Steam listing for Left 4 Dead 2](https://store.steampowered.com/app/550/Left_4_Dead_2/) links a [store header](https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/550/header.jpg?t=1772742214). The shape alone cannot identify which asset NerdHub has stored.

[Open the local comparison page](artwork-preview.html) from a working copy. It starts with three synthetic landscapes and a portrait. The title starts 3% from the top. The preview applies [the card’s crop rule](https://github.com/TheNerdsHub/NerdHub-Frontend/blob/main/src/lib/get-proxy-image.ts). Uncheck **Match card cropping for wide images** to compare the intact image dimensions below. The final column shows the effect of a center crop.

| Source pixels | 460 × 215 details | 375 px phone | 1280 px desktop | Effect of filling the slot |
| --- | ---: | ---: | ---: | --- |
| 920 × 430 | 460 × 215 | 341 × 159 | 239 × 112 | Full title, no loss |
| 1200 × 600 | 430 × 215 | 319 × 159 | 223 × 112 | Full title, 6.5% height lost |
| 1920 × 1080 | 382 × 215 | 283 × 159 | 198 × 112 | Title clipped, 16.9% height lost |
| 264 × 374 | 152 × 215 | 113 × 159 | 79 × 112 | Keep intact. Filling would discard 67% of the height |

Chromium and WebKit both measured 341 × 159.375 and 238.797 × 111.609 CSS pixels for the card slot with the [catalog styles](https://github.com/TheNerdsHub/NerdHub-Frontend/blob/main/src/routes/catalog.css), default font size and expanded desktop sidebar. The preview uses those widths. A high-resolution 16∶9 screenshot can still lose a logo at the edge. Check the actual art with both settings and prefer a closer fit when important text is clipped.

## IGDB selection

Each new IGDB image saves its originating game ID in `headerArt.igdbId` or `portraitArt.igdbId`. **Edit Game → Artwork** shows the original game and flags a different current match. A preserved image keeps its own credit when you relink. Restoring a provider image restores its credit too. Older credits without a game ID remain unknown.

Use [the server-side client](../Services/IgdbClient.cs) with the linked game ID. Fetch `cover`, `artworks` and `screenshots` with image IDs, dimensions and animation flags. Request `artworks.image_type.name` to distinguish logos and icons. [Artwork](https://api-docs.igdb.com/#artwork) uses [image types](https://api-docs.igdb.com/#image-type) in place of the deprecated `artwork_type` field. [Screenshots](https://api-docs.igdb.com/#screenshot) can show HUDs, spoilers or text. A human reviewer should reject these when distracting.

[Candidate ranking](../Services/GameArtwork.cs) excludes animated assets and known logos and icons. A wide image needs at least 460 × 215 pixels and must retain 75% or more of its area under a center crop. For source ratio `s` and target `t = 460/215`, retained area is `min(s/t, t/s)`. Within a source, prefer the least loss, then images at least 920 × 430, then a stable image ID. The browser uses the same aspect threshold when drawing a header. Portraits and extreme aspect ratios stay contained.

[IGDB image variants](https://api-docs.igdb.com/#images) support `t_720p`, which fits within 1280 × 720 while keeping proportions. `t_screenshot_big` can crop to 889 × 500 before the browser sees the image. `t_cover_big` fits within 264 × 374. Keep the provider, linked game ID, image ID, slot and manual selection state with each choice. Rebuild URLs from validated IDs. Removed or replaced images can disappear after 30 days. On a failed load, recheck the same game and image ID before suggesting a replacement. Keep the previous selection through timeouts, 429s or empty results.

[IGDB’s FAQ](https://api-docs.igdb.com/#faq) encourages local data caching and requests visible attribution for commercial partnerships. Confirm the deployment’s applicable terms before redistributing images. Keep the Twitch credentials server-side, show the provider to reviewers and share the [request budget](https://api-docs.igdb.com/#rate-limits) of four requests per second and eight in flight across callers.

## Reproduce the catalog review

1. From a signed-in admin session with IGDB configured, save the JSON response from `GET /api/Games/metadata/artwork`. Each page covers up to 20 linked editions. Pass the previous `next` value as `?after=…` for another page. To select specific editions, repeat `id` with up to 20 distinct NerdHub document IDs and omit `after`. See the [exact sample request](#repeat-the-exact-selection). Do not export cookies or authorization headers.
2. Open [artwork-preview.html](artwork-preview.html) locally, choose the saved pages together, and select a sample of 20 distinct linked titles across PC and consoles. Keep the same IDs on rechecks. The page counts each selected edition once under its best IGDB option and reports eligibility separately. An unmatched ID and a game without any usable images both contribute to **No usable art**. Verify the link before calling either an IGDB coverage gap.
3. Click a title and choose **Load this edition’s images**. The report sends no requests on load or file import. Its optional previews request only known IGDB or Steam image paths, without a referrer. The page shows the current header, up to three suitable landscapes ranked by crop loss across sources, and the cover. Inspect the image IDs, loaded resolution, logo, language and framing at all three sizes. Check local uploads in the editor.
4. For Minecraft, compare `headerImage` with the linked cover ID and check manual flags before calling a portrait an imported cover. For Left 4 Dead 2, verify the exact edition, Steam app ID 550 and a working header. A `steam` status protects a known host and does not test image availability. Never infer ownership from aspect ratio or title.
5. Review `replace` rows only. `manual`, `steam` and `unverified` need no batch action. `missing` has no usable suggestion. `unchanged` already matches. A dry run never writes. After an approved change, rerun on the same IDs and ensure that edition leaves `replace`. On provider failure, expect an error and compare the earlier header and revision with the stored values.
6. Choose **Download proposed changes** to save the selected replacements and empty slots as `nerdhub-artwork-review.json`. Each proposal identifies the edition, name, platform, IGDB game, previous and proposed image IDs, source, dimensions and whether it came from a fixture. The file omits image URLs and protected or unverified slots. Keep real reports private. The file is marked `reviewOnly` and cannot update the library. Confirm individual changes in the [game editor](game-editor.md).

## Public sample on 29 December 2026

**All 20 selected headers were IGDB covers.** I selected ten Windows and ten console titles that had a cover URL and a linked IGDB ID. The signed-out browser loaded each at 264 × 352. No detail response in this sample included a screenshot or a manual override list. The public data describes what was on screen. It cannot establish what other images IGDB offers, who picked a cover or which images are safe to replace. The selection deliberately favors portraits.

On the [live catalog](https://hub.thenerds.cc/games), [Minecraft](https://hub.thenerds.cc/games/6b2a1243fe2d43ade6ceabf6) used [IGDB cover coa77e](https://images.igdb.com/igdb/image/upload/t_cover_big/coa77e.jpg) for IGDB game 121. The centered portrait occupied about 35% of the card width. The title was intact but small, with wide margins. [Left 4 Dead 2](https://hub.thenerds.cc/games/550) used a working [Steam header for app 550](https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/550/header.jpg?t=1772742214) at 460 × 215. It filled the slot and the complete logo was legible. Keep that header. It is the comparison case outside the 20 IGDB titles.

| Live viewport | Slot in CSS pixels | Minecraft image | Left 4 Dead 2 image |
| --- | ---: | ---: | ---: |
| 1280 × 720 catalog | 236 × 110 | 83 × 110 | 236 × 110 |
| 375 × 812 catalog | 328 × 153 | 115 × 153 | 328 × 153 |
| Desktop details | 460 × 215 | 161 × 215 | 460 × 215 |

The browser used `object-fit: contain`. Sizes are rounded. Cropping that portrait to fill would discard about 65% of its height, including the title at the top. Use the separate [Xbox 360 edition](https://hub.thenerds.cc/games/6b2a1243fe2d43ade6ceabf7) for the console comparison.

| Linked edition | Platform | IGDB game | Current image |
| --- | --- | ---: | --- |
| [Minecraft](https://hub.thenerds.cc/games/6b2a1243fe2d43ade6ceabf6) | Windows | 121 | `coa77e` |
| [3 out of 10, EP 1: "Welcome To Shovelworks"](https://hub.thenerds.cc/games/6b2a1243fe2d43ade6cea9a5) | Windows | 136509 | `co2eo2` |
| [Akalabeth: World of Doom](https://hub.thenerds.cc/games/6b2a1243fe2d43ade6cea9bd) | Windows | 131719 | `co5xgi` |
| [Alan Wake 2](https://hub.thenerds.cc/games/6b2a1243fe2d43ade6cea9bf) | Windows | 185246 | `co6jar` |
| [Alan Wake Remastered](https://hub.thenerds.cc/games/6b2a1243fe2d43ade6cea9c0) | Windows | 167611 | `co65aa` |
| [Asgard's Wrath](https://hub.thenerds.cc/games/6b2a1243fe2d43ade6cea9d3) | Windows | 115031 | `co980d` |
| [Betrayer](https://hub.thenerds.cc/games/6b2a1243fe2d43ade6cea9f4) | Windows | 7711 | `co2h9l` |
| [Bio Menace](https://hub.thenerds.cc/games/6b2a1243fe2d43ade6cea9f8) | Windows | 8491 | `co507b` |
| [Dink Smallwood HD](https://hub.thenerds.cc/games/6b2a1243fe2d43ade6ceaa93) | Windows | 272807 | `co79d6` |
| [Football Manager 2021](https://hub.thenerds.cc/games/6b2a1243fe2d43ade6ceaaec) | Windows | 139077 | `co2hkv` |
| [Minecraft: Xbox 360 Edition](https://hub.thenerds.cc/games/6b2a1243fe2d43ade6ceabf7) | Xbox 360 | 94029 | `cobh6x` |
| [ACE COMBAT 6 - FIRES OF LIBERATION](https://hub.thenerds.cc/games/6b2a1243fe2d43ade6cea9b3) | Xbox 360, One, Series | 5476 | `co2sal` |
| [ASTRO BOT Rescue Mission](https://hub.thenerds.cc/games/6b2a1243fe2d43ade6cea9dd) | PlayStation 4 | 102129 | `cocjqn` |
| [ASTRO's PLAYROOM](https://hub.thenerds.cc/games/6b2a1243fe2d43ade6cea9df) | PlayStation 5 | 134597 | `co9hb4` |
| [Back to the Future: The Game - 30th Anniversary Edition](https://hub.thenerds.cc/games/6b2a1243fe2d43ade6cea9e6) | Xbox One | 41592 | `co8jbr` |
| [Beyond Good & Evil HD](https://hub.thenerds.cc/games/6b2a1243fe2d43ade6cea9f5) | Xbox 360, One, Series | 20437 | `co8i88` |
| [Bloodborne](https://hub.thenerds.cc/games/6b2a1243fe2d43ade6ceaa0b) | PlayStation 4 | 7334 | `cob99l` |
| [Burnout Paradise](https://hub.thenerds.cc/games/6b2a1243fe2d43ade6ceaa22) | Xbox 360, One, Series | 620 | `co28p7` |
| [Crackdown](https://hub.thenerds.cc/games/6b2a1243fe2d43ade6ceaa55) | Xbox 360, One, Series | 2896 | `co1w65` |
| [Dance Central Spotlight](https://hub.thenerds.cc/games/6b2a1243fe2d43ade6ceaa6a) | Xbox One | 19901 | `co1ws9` |

### Repeat the exact selection

Once the matching API is deployed with IGDB enabled, open this relative path on that installation as an administrator. It reads the public sample's exact NerdHub editions in one batch. A missing or unlinked edition returns 409. Check that the IGDB IDs still match the table before comparing results. The endpoint sorts by edition ID.

```text
/api/Games/metadata/artwork?id=6b2a1243fe2d43ade6ceabf6&id=6b2a1243fe2d43ade6cea9a5&id=6b2a1243fe2d43ade6cea9bd&id=6b2a1243fe2d43ade6cea9bf&id=6b2a1243fe2d43ade6cea9c0&id=6b2a1243fe2d43ade6cea9d3&id=6b2a1243fe2d43ade6cea9f4&id=6b2a1243fe2d43ade6cea9f8&id=6b2a1243fe2d43ade6ceaa93&id=6b2a1243fe2d43ade6ceaaec&id=6b2a1243fe2d43ade6ceabf7&id=6b2a1243fe2d43ade6cea9b3&id=6b2a1243fe2d43ade6cea9dd&id=6b2a1243fe2d43ade6cea9df&id=6b2a1243fe2d43ade6cea9e6&id=6b2a1243fe2d43ade6cea9f5&id=6b2a1243fe2d43ade6ceaa0b&id=6b2a1243fe2d43ade6ceaa22&id=6b2a1243fe2d43ade6ceaa55&id=6b2a1243fe2d43ade6ceaa6a
```

The admin query has only been tested against local fixtures. The signed-out site recovered from an initial HTTP 403, but no authorized IGDB API credentials were available locally and the public IGDB game page and press kit returned a challenge. Live alternative counts, the top three landscapes and a list of eligible production changes remain open. No live artwork was changed.

## Isolated sample

Open [the comparison page](artwork-preview.html) from a local checkout and choose [the sample](igdb-sample.json) under **Dry-run files**. The fixture flag limits previews to local shapes. Choose **Download proposed changes** to review five existing covers and two empty slots. Clearing the sample disables the download until a proposed change is selected.

Run `./tests/e2e/run.sh --igdb` in the [Docker checkout](https://github.com/TheNerdsHub/NerdHub-Docker/tree/main/tests/e2e) to reproduce the sample with the actual API and MongoDB and simulated Twitch, IGDB and image hosts. Chromium, Firefox and WebKit verified the sample against the API, checked the tally and downloaded the proposed changes without a network request. Separate checks in Chromium and WebKit verified duplicate ID rejection, approved-host filtering and intact portraits.

The first page held ten synthetic PC and ten console editions. It returned five each with usable artwork, screenshots as the best option, a cover only or no usable image. Seven would change (fixture IGDB IDs 970000, 970001, 970010, 970012, 970013, 970016 and 970017). Four were unchanged, four lacked a usable choice, two were manual, one was Steam and two were unverified. The fixtures exercise selection rules and do not predict live coverage.

The three eligible landscapes on the first edition loaded at 920 × 430, 1200 × 600 and 1280 × 720. The matching test Steam header loaded at 460 × 215 and the portrait at 249 × 374. An approved in-fixture relink followed by an individual header restore yielded `unchanged` on repeated reviews. The separate outage edition returned HTTP 502 for a dry run, preview and combined image and metadata edit. Each failure left the existing editor response intact.

## Optional SteamGridDB source

NerdHub’s operator confirmed permission for this use. Put the [SteamGridDB API key](https://www.steamgriddb.com/profile/preferences) in the deployment’s private `STEAMGRIDDB_API_KEY` setting in Compose or `SteamGridDb__ApiKey` on the backend. Recreate the app after a change. The [server client](../Services/SteamGrid.cs) uses bearer authentication with the [SteamGridDB v2 API](https://www.steamgriddb.com/api/v2). The browser never needs the key. A blank key hides the integration. Existing images, manual uploads and IGDB remain independent.

1. In **Edit Game → Artwork → Find Artwork on SteamGridDB**, choose **Find Headers** or **Find Portraits** for the current Steam app. The API uses the edition’s stored app ID. **Find Headers** starts with **Horizontal Grids** and switches to **Heroes** when the first page has no usable grids and no later page. You can switch sources directly below the results heading. A Hero is another choice for the same header. Extra-wide images fit within the card, so space can appear above and below them. **Find Portraits** supplies the optional upright cover in Game Details. Discord can use this cover when the header is unavailable.
2. For other editions, or to review a different title, enter a name and select **Search SteamGridDB**. Check the title, release year and ID, then choose the slot beside the matching game. A verified search result still requires selection. This does not link a store, replace IGDB metadata or change prices.
3. Use **Show More Artwork** to browse additional results, including later pages when every image on a page was filtered out. A missing game returns no matches. When all results on a page fail local checks, the picker lists counts by reason. An empty response from SteamGridDB has no exclusions. **Retry Preview** retries a failed image. You can still upload your own image during a provider outage.
4. Choose a preview and save within 20 minutes. Each preview shows the decoded dimensions and links to the credited artist’s grid or Hero. The saved edition serves a local WebP and keeps the source, artist, image ID, category and stored dimensions. Older credits default to the grid category. Game details credit each slot. The Discord bot credits the displayed image and needs a reachable `NERDHUB_PUBLIC_URL` for local artwork. Restore each slot independently as for a manual upload.

### Validation and delivery

- The server requests static JPEG, PNG and WebP grids and Heroes with `nsfw`, `humor` and `epilepsy` disabled. It rejects flagged or tagged results, missing tag lists, unsupported formats, missing artists and unexpected dimensions. Horizontal grids accept 920 × 430 and 460 × 215. Heroes accept 1920 × 620, 3840 × 1240 and 1600 × 650. Dimensions are checked before scaling to a maximum of 1280 pixels on the long side. Portraits accept 660 × 930, 600 × 900 and 342 × 482.
- The [published schema](https://www.steamgriddb.com/static/openapi.yml) can omit dimensions and MIME type. The [preview service](../Services/SteamGridArtwork.cs) fetches just the images requested by the picker, checks the CDN content type against the decoded format and validates the still image and size before encoding. Invalid previews cannot be selected.
- Only matching static `/grid/` or `/hero/` paths on `https://cdn2.steamgriddb.com` are accepted. The server sends no API key or cookies to that host and follows no redirects. The 8 MiB input limit also applies here. The [existing proxy](../Services/ImageProxy.cs) keeps its Steam and IGDB source restrictions.
- The preview cache is limited to 48 MiB per API process. An opaque selection token pins the reviewed WebP for the administrator, edition, revision and slot. A cache eviction, restart or expired preview requires a new selection. The save checks the app ID and existing edit conditions. A failed request leaves both saved slots unchanged.
- The [admin endpoints](../Controllers/SteamGridController.cs) use `/api/Games/by-id/{id}/steamgriddb`. Append `/search?title=…` for matches. Read `?slot=header&page=0`, `?slot=hero&page=0` or `?slot=portrait&page=0` with an optional `matchToken` for a confirmed title. The response contains `items`, `hasMore` and optional `filterInfo`. Save both horizontal grids and Heroes in the `header` field. Review each item via `/preview?key=…` before sending its token in the [editor request](game-editor.md#api-and-verification).

### Checks

[Unit tests](../Tests/SteamGridTests.cs) cover credential separation, content filters, destination restrictions, decoding, mismatched content and preview reuse. The [Docker artwork tests](https://github.com/TheNerdsHub/NerdHub-Docker/blob/main/tests/e2e/igdb.spec.mjs) run with `./tests/e2e/run.sh --igdb`. The isolated HTTPS fixtures cover IGDB mod submissions, Steam and title lookups, PEAK Hero fallback, pagination, rate limits, retry after failure, blocked redirects, slot and edition mismatches, public image delivery, website and Discord attribution and restoring a saved default. The live SteamGridDB key was unavailable in this checkout, so live quota and artwork coverage remain unmeasured.
