# Comparing storefronts for an edition

The game card combines platform groups and distinct sellers across merged editions. Open a game to see the platform names and the **Storefronts** panel directly below its header. Choose a different entry in **Merged Entries** to see that edition’s links, price and play modes.

## Filter the library

**Available on** uses platform names, supported systems, IGDB evidence and the availability groups assigned to direct links. **Available from** includes linked sellers, including native Steam, link-only products and valid regional deal destinations. **Owned on** reads actual copies and follows owner visibility permissions. Selections within a filter are alternatives. Separate filters intersect at title level and can match different editions or owners. Check **Party Play** for compatibility.

The API accepts repeated `availableOn`, `availableFrom` and `ownedOn` labels from `GET /api/catalog/filters`. Cards, detail and individual merged editions expose `availability.platforms` and `availability.stores`. Configure the labels and icons under [Platforms & Stores](../platforms-and-stores.md).

## Refresh store data

For an existing Steam library, first run **Admin → Platforms & Stores → Match Steam Games to IGDB**. The [matching job](../metadata-flow.md#steam-matching-and-review) can attach IGDB evidence to a Steam game without replacing the Steam title, artwork or price. If a later response contradicts the saved Steam product, both availability and price jobs preserve the last good discovery. Check **Review Steam Games for IGDB**.

The **Missing IGDB links only** scope checks the saved automatic listings. An edition’s fixed Steam link and manually entered URLs do not count as additional automatic stores. Use **All IGDB matches** for a full refresh.

Confirming a match reads the exact IGDB game’s [external products](https://api-docs.igdb.com/#external-game), platform names and websites. The API accepts unscoped or US products. It can construct a direct URL for recognized Steam, Microsoft, Xbox, US PlayStation, App Store, Google Play or Meta product IDs. A recognized product page can supply a missing link. Competing products require review. Matching a title alone cannot create a link. Only provider product IDs feed automatic price matching.

Use **Admin → Platforms & Stores → Refresh Platform & Storefront Availability** or submit `{"kind":"availability"}` to `POST /api/update-jobs` to check all IGDB matches. Add `"missingOnly":true` to check those with no usable automatic product URL, or `"gameId":"…"` to check one edition. A manual link can exist in the missing-only scope. Blacklisted Steam games are skipped. The dedicated task can be scheduled. Regular price runs also check IGDB links over seven days old.

The Store Link Report lists up to 100 changed or unresolved editions. A missing provider response preserves prior results. A failed request can be retried. Use [Store Links](../game-editor.md) to correct just one seller, hide one or review ports and title matches. Manual corrections persist through automatic refreshes. A legacy manual list can gain new sellers unless it was deliberately cleared in full.

## What the tests show

| Input | Details and link behavior |
| --- | --- |
| Steam only | The server builds the exact app URL, including when another provider supplies the winning Steam price. A free app displays Free. A failed request displays Price check failed. A successful check without a usable price displays Unavailable. |
| IGDB and console only | A verified product can supply a link with no price. An ID without a URL is useful for price lookup but has no clickable destination. Xbox console products and Windows Store products retain separate identities. A duplicated website or alias resolves to one store row. |
| Merged Steam titles | In the test pair, querying app 201 through its merged title gives its own Steam link and $12.99 observation. GOG at $9.99 wins. The sibling's Steam offer and unrelated links stay out of the comparison. Specs and the header use the same offer. |
| Unlinked | No Storefronts panel. A Playnite library source and an owner's platform describe a copy, without proving there is a product URL. |
| Historical prices | The provider's stale flag and explicit expiries remove offers from contention. The display retains a labeled last-known amount and shows when an expired deal ended. The 48-hour freshness check remains specific to alert delivery. |
| Corrected links | A saved product link for the selected seller takes precedence over the provider URL on the edition, in Wishlists, in Game Night and in lookup. The observed price, currency, expiry and compatibility stay unchanged. A Steam app keeps its canonical destination. |

The [API tests](../../Tests/StorePricesTests.cs) cover the provider and edition cases. The browser suite uses Local fixture 49 for the public product pair below and Local fixture 50 for an edition with distinct console and PC products. In both cases the tests use isolated databases.

Cards and headers show configured game platform labels. Purchase listings use the configured store label, group and order. Administrators manage those values under **Admin → Platforms & Stores**. Cards, including featured games, resolve the seller from provider evidence and its saved ID so an obsolete display name can be removed. A seller link does not establish ownership or crossplay.

## Live comparison on 29 December 2026

The signed-out [library](https://hub.thenerds.cc/games?q=Minecraft) and [Minecraft detail page](https://hub.thenerds.cc/games/6b2a1243fe2d43ade6ceabf6) both showed **PC (Windows) · Xbox**. The public record identified Windows as the platform and Xbox as the source. All three merged entries listed PC (Windows). Minecraft appeared with Xbox and Meta sources, and Minecraft for Windows with Xbox.

The deployed Storefronts panel showed **Microsoft Store** under First-Party PC and **Xbox** under First-Party Console. Both pointed to product `9PJ8266BHFWN`. The [Microsoft Store link](https://www.microsoft.com/en-us/p/-1-/9PJ8266BHFWN) redirected to [Minecraft Java Edition on Xbox](https://www.xbox.com/en-US/games/store/minecraft-java-edition/9PJ8266BHFWN), which lists PC as the playable platform. The second link supplies no evidence of console support. The [Xbox 360 edition](https://hub.thenerds.cc/games/6b2a1243fe2d43ade6ceabf7) has a separate catalog record, console platform, IGDB game 94029 and marketplace product `66acd000-77fe-1000-9115-d802584111f7`.

The local build resolves the generic Xbox website in the context of Windows. Storefronts and Edit Game use one Microsoft Store destination for this product. The original provider records and copy sources stay intact. A different console product keeps its own listing. [Left 4 Dead 2](https://hub.thenerds.cc/games/550) had a Steam shortcut on the deployed build and no Storefronts panel. The local build also lists the lone [Steam seller](https://store.steampowered.com/app/550/) under Storefronts.

## Desktop at 1280 pixels

![Three store groups beside each other, showing two links, a last-known price and an expired deal](storefronts-1280.png)

## Phone at 375 pixels

![The same three groups stacked vertically with the offer labels aligned alongside each store](storefronts-375.png)

Run `tests/e2e/run.sh acquisition-stores.spec.mjs` in NerdHub-Docker to regenerate both comparison screenshots in the reported artifacts directory.
