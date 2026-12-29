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

The [API tests](../../Tests/StorePricesTests.cs) cover the provider and edition cases. The browser suite uses the seeded catalog with an extra console and PC comparison on Local fixture 50. These are test examples. The earlier live walkthrough found separate Microsoft Store and Xbox groups for Minecraft and no Steam-only section for Left 4 Dead 2. The unattended signed-out production request returned 403, so those live records could not be independently checked.

Cards and headers show configured game platform labels. Purchase listings use the configured store label, group and order. Administrators manage those values under **Admin → Platforms & Stores**. Cards, including featured games, resolve the seller from provider evidence and its saved ID so an obsolete display name can be removed. A seller link does not establish ownership or crossplay.

## Desktop at 1280 pixels

![Three store groups beside each other, showing two links, a last-known price and an expired deal](storefronts-1280.png)

## Phone at 375 pixels

![The same three groups stacked vertically with the offer labels aligned alongside each store](storefronts-375.png)

Run `tests/e2e/run.sh acquisition-stores.spec.mjs` in NerdHub-Docker to regenerate both comparison screenshots in the reported artifacts directory.
