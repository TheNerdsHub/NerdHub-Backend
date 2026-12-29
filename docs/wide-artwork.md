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

Use [the server-side client](../Services/IgdbClient.cs) with the linked game ID. Fetch `cover`, `artworks` and `screenshots` with image IDs, dimensions and animation flags. Request `artworks.image_type.name` to distinguish logos and icons. [Artwork](https://api-docs.igdb.com/#artwork) uses [image types](https://api-docs.igdb.com/#image-type) in place of the deprecated `artwork_type` field. [Screenshots](https://api-docs.igdb.com/#screenshot) can show HUDs, spoilers or text. A human reviewer should reject these when distracting.

[Candidate ranking](../Services/GameArtwork.cs) excludes animated assets and known logos and icons. A wide image needs at least 460 × 215 pixels and must retain 75% or more of its area under a center crop. For source ratio `s` and target `t = 460/215`, retained area is `min(s/t, t/s)`. Within a source, prefer the least loss, then images at least 920 × 430, then a stable image ID. The browser uses the same aspect threshold when drawing a header. Portraits and extreme aspect ratios stay contained.

[IGDB image variants](https://api-docs.igdb.com/#images) support `t_720p`, which fits within 1280 × 720 while keeping proportions. `t_screenshot_big` can crop to 889 × 500 before the browser sees the image. `t_cover_big` fits within 264 × 374. Keep the provider, linked game ID, image ID, slot and manual selection state with each choice. Rebuild URLs from validated IDs. Removed or replaced images can disappear after 30 days. On a failed load, recheck the same game and image ID before suggesting a replacement. Keep the previous selection through timeouts, 429s or empty results.

[IGDB’s FAQ](https://api-docs.igdb.com/#faq) encourages local data caching and requests visible attribution for commercial partnerships. Confirm the deployment’s applicable terms before redistributing images. Keep the Twitch credentials server-side, show the provider to reviewers and share the [request budget](https://api-docs.igdb.com/#rate-limits) of four requests per second and eight in flight across callers.

## Reproduce the catalog review

1. From a signed-in admin session with IGDB configured, save the JSON response from `GET /api/Games/metadata/artwork`. Each page covers up to 20 linked editions. Pass the previous `next` value as `?after=…` for another page. For a particular edition use `?id=…` with the NerdHub document ID alone. Do not export cookies or authorization headers.
2. Open [artwork-preview.html](artwork-preview.html) locally, choose the saved pages together, and select a sample of 20 distinct linked titles across PC and consoles. Keep the same IDs on rechecks. The page counts each selected edition once under its best IGDB option and reports eligibility separately. An unmatched ID and a game without any usable images both contribute to **No usable art**. Verify the link before calling either an IGDB coverage gap.
3. Click a title and choose **Load this edition’s images**. The report sends no requests on load or file import. Its optional previews request only known IGDB or Steam image paths, without a referrer. The page shows the current header, up to three suitable landscapes ranked by crop loss across sources, and the cover. Inspect the image IDs, loaded resolution, logo, language and framing at all three sizes. Check local uploads in the editor.
4. For Minecraft, compare `headerImage` with the linked cover ID and check manual flags before calling a portrait an imported cover. For Left 4 Dead 2, verify the exact edition, Steam app ID 550 and a working header. A `steam` status protects a known host and does not test image availability. Never infer ownership from aspect ratio or title.
5. Review `replace` rows only. `manual`, `steam` and `unverified` need no batch action. `missing` has no usable suggestion. `unchanged` already matches. A dry run never writes. After an approved change, rerun on the same IDs and ensure that edition leaves `replace`. On provider failure, expect an error and compare the earlier header and revision with the stored values.
6. Choose **Download proposed changes** to save the selected replacements and empty slots as `nerdhub-artwork-review.json`. Each proposal identifies the edition, name, platform, IGDB game, previous and proposed image IDs, source, dimensions and whether it came from a fixture. The file omits image URLs and protected or unverified slots. Keep real reports private. The file is marked `reviewOnly` and cannot update the library. Confirm individual changes in the [game editor](game-editor.md).

**Status on 29 December 2026.** The signed-out catalog and game requests returned HTTP 403 and no local IGDB credentials were available. Live coverage counts, artwork identities for the two examples, logo comparisons and a production change list remain unverified. No live artwork was changed.

## Isolated sample

Open [the comparison page](artwork-preview.html) from a local checkout and choose [the sample](igdb-sample.json) under **Dry-run files**. The fixture flag limits previews to local shapes. Choose **Download proposed changes** to review five existing covers and two empty slots. Clearing the sample disables the download until a proposed change is selected.

Run `./tests/e2e/run.sh --igdb` in the [Docker checkout](https://github.com/TheNerdsHub/NerdHub-Docker/tree/main/tests/e2e) to reproduce the sample with the actual API and MongoDB and simulated Twitch, IGDB and image hosts. Chromium, Firefox and WebKit verified the sample against the API, checked the tally and downloaded the proposed changes without a network request. Separate checks in Chromium and WebKit verified duplicate ID rejection, approved-host filtering and intact portraits.

The first page held ten synthetic PC and ten console editions. It returned five each with usable artwork, screenshots as the best option, a cover only or no usable image. Seven would change (fixture IGDB IDs 970000, 970001, 970010, 970012, 970013, 970016 and 970017). Four were unchanged, four lacked a usable choice, two were manual, one was Steam and two were unverified. The fixtures exercise selection rules and do not predict live coverage.

The three eligible landscapes on the first edition loaded at 920 × 430, 1200 × 600 and 1280 × 720. The matching test Steam header loaded at 460 × 215 and the portrait at 249 × 374. An approved in-fixture relink followed by an individual header restore yielded `unchanged` on repeated reviews. The separate outage edition returned HTTP 502 for a dry run, preview and combined image and metadata edit. Each failure left the existing editor response intact.

## Optional SteamGridDB source

**Keep SteamGridDB disabled.** The [official client](https://github.com/SteamGridDB/node-steamgriddb) describes a key from account preferences and bearer authentication. The [SDK source](https://github.com/SteamGridDB/node-steamgriddb/blob/master/src/index.ts) documents grid lookups. A [Minecraft collection](https://www.steamgriddb.com/collection/19991) includes 920 × 430 and 600 × 900 art. [Other grid listings](https://www.steamgriddb.com/game/10255/grids/2) also show 460 × 215. These examples establish that the formats exist. They give no evidence about the source of NerdHub’s current Minecraft image.

The [asset browser](https://www.steamgriddb.com/game/38365/heroes/2) and [changelog](https://changelog.steamgriddb.com/) show static and animated choices, format and content filters. The public [API v2](https://www.steamgriddb.com/api/v2), [terms](https://www.steamgriddb.com/terms) and [FAQ](https://www.steamgriddb.com/faq) pages returned no readable body during this review. The wire parameters and complete size list below use a [secondary API reference](https://context7.com/websites/steamgriddb_api_v2) and need confirmation against a live account.

The [prototype](../Services/SteamGrid.cs) has no application registration, route, environment setting, database writes or image downloads. Its [offline tests](../Tests/SteamGridTests.cs) use a mock HTTP handler.

- Prefer `GET /grids/steam/{appId}` for a verified Steam match. For title-only searches, `GET /search/autocomplete/{term}` yields review choices. Check the edition and release date, then pass an explicitly selected SteamGridDB ID to `GET /grids/game/{id}`. A verified result alone does not select a game.
- Request static JPEG, PNG and WebP images. Limit headers to 920 × 430 or 460 × 215 and portraits to 660 × 930, 600 × 900 or 342 × 482. Set `nsfw=false`, `humor=false` and `epilepsy=false`. The prototype rejects tagged results, missing tags, explicit animation flags, unexpected sizes or formats and missing author names. It retains the grid ID and credit and discards provider URLs. Human review and decoded still-image validation remain necessary.
- Before enabling, verify server-side key access, quota, rate-limit handling, permitted shared display, author and provider credit, hotlinking, thumbnail and full-image storage, conversion, retention and deletion requirements. Keep keys out of URLs, browser responses and logs. Validate any new image host and redirect policy before requesting bytes.
- [Compose](https://github.com/TheNerdsHub/NerdHub-Docker/blob/main/docker-compose.yml) restricts imgproxy to Steam and IGDB sources, no redirects or private addresses, and an 8 MiB input limit. [NerdHub’s proxy](../Services/ImageProxy.cs) requests AVIF and can fall back to a raster response. The [browser helper](https://github.com/TheNerdsHub/NerdHub-Frontend/blob/main/src/lib/get-proxy-image.ts) can return an unsupported URL directly. Withhold SteamGridDB image URLs until delivery is authorized and tested. Keep manual upload and existing choices independent of provider availability.
