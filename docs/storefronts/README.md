# Comparing storefronts for an edition

Use the **Storefronts** jump link in Game Links to compare places to buy the selected edition. The Steam shortcut remains useful when only one seller is available. A separate library page would answer a different question about browsing by store, which needs confirmation.

## What the tests show

| Input | Details and link behavior |
| --- | --- |
| Steam only | The server builds the exact app URL, including when another provider supplies the winning Steam price. A free app displays Free. A failed request displays Price check failed. A successful check without a usable price displays Unavailable. |
| IGDB and console only | A verified product can supply a link with no price. An ID without a URL is useful for price lookup but has no clickable destination. Xbox console products and Windows Store products retain separate identities. A duplicated website or alias resolves to one store row. |
| Merged Steam titles | In the test pair, querying app 201 through its merged title gives its own Steam link and $12.99 observation. GOG at $9.99 wins. The sibling's Steam offer and unrelated links stay out of the comparison. Specs and the header use the same offer. |
| Unlinked | No jump link or panel. A Playnite library source and an owner's platform describe a copy, without proving there is a product URL. |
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
