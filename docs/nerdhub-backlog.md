# NerdHub product backlog

These 28 work items cover the original requests, Quote of the Day rotation, walkthrough findings and follow-ups. The [member and admin changes](#member-and-admin-follow-ups) extend the original checklist. Items 17–22 came from isolated test data. The signed-out review of the live site on December 29, 2026 informed items 19 and 23–26.

## Delivery record

On 29 December 2026, all 28 items were reviewed across the API, frontend, Docker tests and Discord bot. **101 checks are complete. Five require live provider access** across [artwork](#02-wide-artwork) and [avatars](#11-avatars). The original descriptions and pinned client links below describe the starting point. Each outcome records the decision and current behavior. Checked boxes mean the implementation or investigation is complete. The new code has been verified locally.

- **Rollout** — deploy the matching components together after reviewing the [platform migration](platforms-and-stores.md) and [account recovery guide](account-linking.md). Re-register the bot commands once in their existing scope to enable autocomplete for `/randomgame platform` and `/sharedgame store`. No push, deployment, live database change or provider configuration change was made during this work.
- **Access** — OIDC-enabled installations require membership for owner identities, Game Night and quotes. Trusted-network mode retains the existing browser member and admin policies. Personal profiles, member sharing, provider links and price subscriptions always require individual sign-in.
- **External follow-up** — compare alternative images for the [20 public editions](wide-artwork.md#public-sample-on-29-december-2026) with an authorized IGDB client. Check the deployed Authentik settings and avatar flow. Permission for SteamGridDB was confirmed by the operator. No live SteamGridDB key was present in the checkout. The live bot sent no test messages.

### Member and admin follow-ups

| Workflow | What changed |
| --- | --- |
| **Games → Add Game** | All signed-in members can open `/games/add`. **Did you mean?** checks titles, aliases, spelling, merged editions and Steam or IGDB IDs. The [member route](../Controllers/GameSubmissions.cs) creates new records only. It rechecks exact matches on save. **Add me as an owner** starts checked and shows the verified primary Steam account or the named owner. Clear it to submit without an owner. Only admins can assign others or update existing records. |
| **Edit Game → Artwork** | [SteamGridDB](wide-artwork.md#optional-steamgriddb-source) offers separate headers and portraits using the linked Steam app or a confirmed search match. The website and bot credit the selected image. Set `STEAMGRIDDB_API_KEY` in the private Compose environment and recreate the app to enable the picker. |
| **Admin → Games → Merge Suggestions** | **Likely Duplicate Games** includes a **Mods Only** filter. [Mod suggestions](../Services/GameMergeSuggestions.Mods.cs) show the evidence and base edition. **Configure Party Play** edits that edition while keeping the entries separate. **Review Merge** combines them after confirmation. **Keep Separate** remembers exceptions. Ambiguous parents are skipped. Older IGDB links gain parent information on the next eligible storefront refresh. |
| **Edit Quotes → Reassign Selected** | Select a run of active or archived quotes, preview a [speaker replacement](#14-reassignment) and confirm. Only the exact stored speaker changes. |
| **Wishlists → Price Alerts** | **My Price Alerts** is the private, on-site history. [Optional Discord DMs](#22-edit-price-targets) send new matches to the verified account. Both delivery settings start off. |

### Local verification

The table below records the original backlog run. The later cross-repository review, performance measurements and [account linking](account-linking.md) checks are recorded in `NerdHub-Docker/docs/code-review-2026-12-29.md`.

The [Docker suite](https://github.com/TheNerdsHub/NerdHub-Docker/tree/main/tests/e2e) ran from local snapshots with the repository’s Compose files, a temporary Buildx plugin, isolated MongoDB databases and simulated identity, store and Discord services. The signed-out production site was available on retry. It still showed the original owner controls, artwork and storefront behavior. The [Minecraft and Steam comparison](storefronts/README.md#live-comparison-on-29-december-2026) records what the deployed version displayed. Live artwork, user records and settings were left unchanged. New links on other repositories’ `main` branches refer to local checkouts until publication.

| Scope | Verified result |
| --- | --- |
| Release build | All 747 backend tests passed on .NET 10. Frontend checks, the production build and all 51 tests passed. Discord compiled and passed type checking, lint and 92 tests. |
| Browser and API | All 214 default Chromium and API checks passed, covering 145 OpenAPI operations. All 13 opt-in checks passed separately for provider integration, catalog performance, prices and the database outage. All 174 browser cases passed in both Firefox and WebKit. |
| Mobile | With a throttled Pixel 7 profile, all nine runs restored scroll within 32 pixels. After Back, the median time to filtered cards was 65 ms and the median to scroll restoration was 98 ms. |
| Deployment and data | Setup and release preflight tests passed. Both TypeScript clients matched the API responses. The restore drill checked both databases, a pending Discord digest, indexes and repeated profile rollback. Raw quote documents retained speaker changes after an alias undo and Discord reimport. The readiness probe failed as expected with MongoDB stopped and liveness remained healthy. |
| Upgrade | The [platform rehearsal](platforms-and-stores.md#deployment-notes) started with the December 23 release. Initial collection, restart, interrupted migration recovery, repeat CSV scans and an explicitly empty registry all passed. |
| Provider fixtures | Ten IGDB and SteamGridDB scenarios passed in Chromium, Firefox and WebKit, including a member-submitted mod matched by its IGDB parent, the [20-title sample](wide-artwork.md#isolated-sample), paging, preview failures, Discord credits, offline export, relinking and restore. |
| Catalog and prices | Repeated queries agreed on 5,057 records with 0, 1 and 100 merges. Price refresh confirmed 5,005 writes for each source. Only the mismatched item was retried. |

## Suggested delivery order

| Start here | Work items | Why |
| --- | --- | --- |
| First priority | [Owner privacy and Game Night access](#23-owner-privacy) | Protect the player directory shared by the catalog and Game Night. |
| Platform setup | [Admin → Platforms & Stores](#28-platforms-and-stores) → [Playnite labels](#26-playnite-platform-and-store-labels) and [profile platforms](#10-platforms) | Define names and aliases once so imports, profiles and store filters use the same configuration. |
| Library usability | [Mobile Party Play filters](#24-mobile-party-play-filters), [game search aliases](#25-game-search-aliases) | Make all filters reachable on phones and let admins configure common abbreviations in Edit Game. |
| Navigation | [Sign-in destination](#17-sign-in-destination), [Game Night drafts](#18-game-night-drafts), [returning from game details](#19-returning-from-game-details) | Preserve where people were and what they were working on. |
| Game Night | [Planner filters](#27-game-night-filters) | Remove system requirements from the planner and make the Party Play status explicit. |
| Deals and alerts | [Catalog pricing](#21-catalog-pricing), [edit price targets](#22-edit-price-targets) | Use the price update as the authority for both views. |
| Small, independent changes | [Theme](#08-theme), [Back](#09-back), [Sign Out](#12-sign-out), [View Library](#15-view-library) | These have clear UI targets. Update the shared sign-in test helper alongside Sign Out. |
| Quote browsing | [Group controls](#07-group-controls) → [bulk controls](#06-bulk-controls) → [Kanban](#05-kanban) and [shared quote views](#20-shared-quote-views) | Agree on how collapsed groups behave before loading more of them. |
| Data corrections and integrations | [Reassignment](#14-reassignment), [daily quote rotation](#16-daily-quote-rotation), [daily posters](#04-daily-posters), [avatars](#11-avatars) | Posters use the daily selection and refresh after reassignment. Avatar configuration can proceed separately. |
| Investigate in parallel | [Storefronts](#01-storefronts), [wide artwork](#02-wide-artwork) → [game editor](#03-game-editor), [account linking](#13-account-linking) | Resolve the destination for Storefronts, the artwork rules and who can approve account links before building those workflows. |

Admin actions below follow NerdHub’s [existing access policy](../Authentication/Access.cs). With OIDC disabled, browsers have admin access. Personal settings, account linking and any member directory require an individual sign-in.

## 01 Storefronts

**Investigation · Frontend and Backend**

**Implemented and compared.** A game-level jump link opens the selected edition’s listings, including a single Steam seller. Empty destinations are hidden. [Desktop and phone examples](storefronts/README.md) explain the price and listing cases. Store names and corrected links follow the selected edition in cards, details, wishlists, planning and Discord results. A library-wide store browser still needs a separate product decision.

Where should someone looking at a game go to compare prices and buy the right edition? Today [game details][details] renders a [Storefronts panel][stores]. It builds a Steam row from an app ID, then hides the whole panel unless extra storefronts or offers exist. In the live walkthrough, Minecraft showed Microsoft Store and Xbox in separate groups. Left 4 Dead 2 had a Steam link in the header and no Storefronts section. Use both as comparison cases and follow [the catalog pricing decision](#21-catalog-pricing).

**Original question.** Does “tab” mean a section within a game or a library-wide view for browsing by store? Start with a **Storefronts** jump link beside Achievements on game details. A library-wide view would need store filters, counts and its own navigation. Confirm which task members want before adding a route.

- [x] Trace Steam-only, IGDB-only, merged-edition, console-only and unlinked examples from the API to the screen. Record missing links, duplicate rows and any price disagreement. Decide whether a lone Steam row should be visible.
- [x] Show a desktop and mobile example with first-party PC, console and third-party PC listings. Distinguish free, unavailable, link-only, expired and last-known offers.
- [x] Verify that links and the best current price refer to the selected edition. Exclude stale and expired offers from comparisons. Hide an empty destination. Add the cases to [store price tests](../Tests/StorePricesTests.cs) and [browser coverage][features].
- [x] Include the [Playnite label follow-up](#26-playnite-platform-and-store-labels) when deciding which platform and store information belongs on cards, in the game header and under Storefronts. Read store names, groups and ordering from [Admin → Platforms & Stores](#28-platforms-and-stores).

## 02 Wide artwork

**Provider investigation · Backend and Frontend**

**Public images checked. Provider comparison pending.** All [20 selected live editions](wide-artwork.md#public-sample-on-29-december-2026) use 264 × 352 IGDB covers. On desktop and mobile, Minecraft’s full portrait occupies about 35% of the available width. The Left 4 Dead 2 header fills the slot. The public API omits the alternatives and override flags needed to safely propose replacements. A [repeatable request](wide-artwork.md#repeat-the-exact-selection) selects those same 20 editions on an upgraded installation with IGDB configured.

**Local dry run complete.** Choose the [offline sample](igdb-sample.json) under **Dry-run files** on the [comparison page](artwork-preview.html). Ten synthetic PC and ten console titles produced five of each best outcome. **Download proposed changes** lists five existing covers and two empty slots. The test checked the top three landscapes, repeat reads, an approved change, a legacy upload and an outage. The fixture distribution cannot predict live coverage.

[Cards][card] and [game details][details] use a 460 × 215 header. [Steamworks](https://partner.steamgames.com/doc/store/assets/libraryassets) calls the matching 920 × 430 asset a **Library Header**. The portrait Library Capsule and much wider Library Hero serve different layouts. [NerdHub’s IGDB client](../Services/IgdbClient.cs) fetches cover art and [the importer](../Controllers/GameMetadataController.cs) can put a portrait cover into `headerImage`.

[IGDB](https://api-docs.igdb.com/#artwork) provides artwork of varying proportions and [screenshots](https://api-docs.igdb.com/#screenshot). Test this query against an already matched IGDB game ID, replacing 123 with the intended ID. Use the existing server-side client.

```text
POST https://api.igdb.com/v4/games
fields id,name,cover.image_id,
       artworks.image_id,artworks.width,artworks.height,artworks.image_type,
       screenshots.image_id,screenshots.width,screenshots.height;
where id = 123;
limit 1;
```

- [x] Exercise the exact linked-ID query, comparison and category counts on 20 isolated titles.
- [ ] For a live sample of 20 linked titles across PC and console, record how many have usable wide art, only screenshots, only covers or nothing. Compare the three closest landscape candidates to 460:215 at actual card size. Check resolution, logos and cropping.
- [x] Propose this order for the header slot — admin selection, valid Steam header, landscape IGDB artwork, suitable screenshot, contained cover, placeholder. Keep portraits intact. Store the source and image ID so broken images can be refreshed.
- [x] Preview candidates on mobile and desktop. Confirm repeatability, skip behavior and failure handling against the isolated provider.
- [ ] Use the [verified Minecraft and Left 4 Dead 2 comparison](wide-artwork.md#public-sample-on-29-december-2026) to check override flags and generate a live dry-run list of covers that would change. Skip manual uploads and working Steam headers. Confirm a repeat run after an approved change makes no further changes and a failed provider request preserves the previous image. Those checks already pass locally.

## 03 Game editor

**Feature · Frontend, Backend and Docker · Uses 02**

**Implemented.** [Field inventory, validation and restoration](game-editor.md) maps all 74 public response properties. The editor works on one underlying edition and preserves individual overrides. A pending save cannot replace a draft on another edition. Existing library copies survive source edits, restores and first-time Steam links. Legacy uploads without override flags remain visible and protected. Header and portrait slots have current layouts. Hero, logo and icon slots have no current consumer. [SteamGridDB](wide-artwork.md#optional-steamgriddb-source) is an optional server-side image source. Manual uploads and IGDB work independently. Without a key, the picker stays hidden and saved images remain available.

Give an admin one place to correct a game, see where each value came from and restore individual provider defaults. [Edit Game][editor] handles title, platform, summary, notes and some owner changes. [Manual Games](../Controllers/ManualGamesController.cs) accepts a cover at creation. [Steam refresh](../Services/SteamService.cs) explicitly protects just three metadata fields in its manual override loop.

| Deliverable | What to build |
| --- | --- |
| Field inventory | Map every [detail field](../Models/GameDetailResponse.cs) to an editor, an existing management action or a read-only reason. Include manual, Steam, IGDB, Playnite and merged games. Label the exact edition being edited. |
| Metadata | Edit descriptions, developers, publishers, release date, genres, categories, supported systems, requirements, languages, controller support, website and store links alongside current fields. Define validation and the difference between clearing a value and restoring sync. |
| Platforms and stores | Search the [admin-managed list](#28-platforms-and-stores) by name or alias for the game's platform, source and owner copies. Link to the admin screen to resolve unfamiliar labels. |
| Search aliases | Add a [Search Aliases field](#25-game-search-aliases) beside Game Title so admins can maintain abbreviations and alternate spellings for each game. |
| Specialized actions | Expose ownership, Party Play, provider matching and merge tools from the editor. Keep document IDs, live price observations, imported playtime and achievements under their existing workflows. Require a preview before relinking a provider. |
| Artwork picker | Start with wide header and portrait cover. Show current art, searchable alternatives, source, dimensions and previews in the actual layouts. Support upload, replace, remove and restore per slot. Evaluate hero, logo and icon slots where NerdHub can display them. |

Prototype the [SteamGridDB API v2](https://www.steamgriddb.com/api/v2) as an optional source. Verify API access, permitted use, attribution, caching and content filters before enabling it. Prefer an exact game ID and require confirmation for title matches. Keep keys on the server. Check [image proxy restrictions][proxy] and [deployment configuration][compose]. Preserve manual upload if the service is unavailable.

- [x] Extend `editRevision` and `manualFields` so changes survive Steam refresh, IGDB relinking and reimport. Restore one field without resetting others. Test a stale edit returning 409 and an unauthorized write being rejected with OIDC enabled.
- [x] Reuse [image validation](../Services/GameCover.cs) for still JPEG, PNG and WebP uploads. Show useful errors for corrupt or oversized files. A failed replacement leaves the previous image in place.
- [x] Verify a saved edit on cards, details, a second browser tab and relevant Discord results. Test merged editions and undoing a merge. Sibling editions retain their own values.

## 04 Daily posters

**API comparison and prototype · Discord and Backend**

**Implemented locally.** [Renderer comparison, phone previews, credits and permissions](daily-posters.md). The bot uses the same daily selection, rechecks the version before reusing an image and falls back to one text reply. The renderer uses three bundled photos and sends no quote data to a hosted image service. Scheduled posting remains out of scope.

Keep the existing [daily command][daily] and the server’s own quote. Give it the feel of a motivational poster with a scenic photo, oversized type, a subtle dark overlay and a smaller speaker credit. Keep the text embed readable without the image.

| Option | What it provides | What to check |
| --- | --- | --- |
| [Pixabay](https://pixabay.com/api/docs/) | Search for horizontal, safe-search photos using fixed themes such as mountains, ocean or mist. Render text in NerdHub. | Cache API requests for 24 hours, respect download and attribution rules and avoid permanent hotlinks. Verify the intended automated use. |
| [Bannerbear](https://developers.bannerbear.com/v2/) | Populate a designed template with a photo, quote and speaker fields. | The service receives the submitted content. Check retention, pricing and completion time. |
| [Cloudinary](https://cloudinary.com/documentation/transformation_reference) | Apply text overlays and image transformations to chosen backgrounds. | Text may appear in transformation URLs and logs. Check delivery controls, cost and multiline layout. |

**Recommendation.** Start with a curated set of approved backgrounds and render locally in the backend using the existing SkiaSharp dependency. Use Pixabay to find additional backgrounds. Keep quote text, names and guild identifiers inside NerdHub and Discord. The bot can fetch the result through its existing internal API. Add a hosted renderer only after resolving content sharing.

- [x] Compare three sample posters with a short quote, a long quote and a conversation. Test Unicode, emoji, contrast and phone previews. If text cannot fit legibly, use the existing embed.
- [x] Use the quote returned by the [daily quote rotation](#16-daily-quote-rotation). Revalidate the active quote before serving a cached poster. Include quote ID and rendered content in the cache key so reassignment, alias changes, archival or deletion cannot serve outdated art.
- [x] Verify a stable result within a day, isolation across servers and the existing no-quotes response. A timeout, missing attachment permission or rendering failure still delivers one text reply. Document bot permissions. Automatic scheduled posting is a separate decision.

## 05 Kanban

**Behavior change · Frontend and Docker · Coordinate with 06 and 07**

**Implemented.** Kanban appends at either edge and restores the active column and its vertical position. Table keeps page controls. The browser suite covers split columns, retries, canceled loads, collapsed boards, conversations and Back in both archives.

[Archive.svelte][archive] gives Grid infinite loading and sends Kanban and Table through the pager. [The browser test][quote-tests] explicitly expects this. The board scrolls **horizontally** while each column scrolls **vertically**. The [API groups results](../Services/QuoteGrouping.cs) before returning batches of 48 placements, so a batch can end halfway through a column.

- [x] Reuse [Grid’s loading logic][grid] with a trigger near the board’s right edge and another at the bottom of a partially loaded final column. Both request the same next batch once. Keep Load More and Retry reachable, including when columns are collapsed. Keep Table paginated.
- [x] Test one speaker with over 48 quotes, many short columns, and a conversation spanning two speakers. Append to the correct column, deduplicate by quote ID plus group and preserve unique totals. Avoid loading the entire archive when the board is collapsed.
- [x] Restore the board position and active column depth after opening a permalink and going Back. Cancel old requests on filter or sort changes. Test active and archived views, touch and keyboard. Update [the documented behavior][frontend-readme] and split Kanban out of the Table paging assertion.

## 06 Bulk controls

**Feature · Frontend · Build on 07**

**Implemented.** The default applies across the filtered result and exceptions apply per group. The quote selection still spans the entire matching set. Changing the search or filters starts a fresh expanded view.

Add **Collapse All** and **Expand All** once in the shared quote toolbar for Grid, Table and Kanban. Proposed scope is the entire filtered result, including groups loaded later.

- [x] Keep a default expanded or collapsed state plus individual exceptions. Collapse All, reopen one group, then load more results. Only that group stays open. Expand All clears exceptions without fetching every page.
- [x] Keep headings and counts visible. Preserve selections, filters, ordering and the existing Select All Visible behavior. Retain state across views, sorting and Back. Reset the default on a new search or filter and keep the archive separate.
- [x] Verify keyboard operation, focus and readable labels on narrow screens. Omit the controls for an empty result or a single-quote permalink.

## 07 Group controls

**Bug · Frontend and Docker · Start the quote work here**

**Fixed.** The shared header works for all three group types. [Quote browser coverage][current-quotes] checks grouping independent of sort, both directions, keyboard toggles, matching names and archive state.

In [the shared results renderer][archive], `canCollapse` requires `groupBy === 'quotedPersons' && !single`. This explains the missing buttons for **Group By → Submitter** and **Channel**. **Sort By → Submitter** with Person grouping should still show them under this condition. Reproduce both paths before closing the report.

- [x] Use one group header in all three views. Key state by group type and label so a person and a channel named “Alex” stay independent. Preserve person-only selection actions and the single-quote exception.
- [x] In [quote-library.spec.mjs][quote-tests], exercise Person, Submitter and Channel grouping against Time, Submitter and Person sorting in both directions. Include Number of Quotes, which currently forces Person grouping. Scope test selectors to Group Quotes or Sort Quotes.
- [x] Confirm each group toggles independently by click, Enter and Space, exposes the correct expanded state and retains its count. Repeat after changing views and in Archived Quotes.

## 08 Theme

**Behavior change · Frontend**

**Implemented.** First paint and hydration read the same precedence. Manual choices persist. **Use System** clears the override and resumes following device changes. [Navigation tests][current-navigation] hold the app scripts during the first-paint check.

**NerdHub currently skips the OS preference.** [The layout][layout] starts dark and reads `nerdhub-light` on mount. Use this precedence on first paint and during hydration.

| Saved browser preference | OS or browser signal | Result |
| --- | --- | --- |
| Boolean `true` or `false` | Any | Explicit light or dark respectively |
| Absent, invalid or storage unavailable | Light | Light |
| Absent, invalid or storage unavailable | Dark, unavailable or inconclusive | Dark |

- [x] Check `prefers-color-scheme` before the first visible render. Keep the root class, theme switch and browser theme color consistent. Preserve existing saved choices, including `false`.
- [x] Follow OS changes until the user makes a manual choice. Save only deliberate choices. Consider a **Use System** action to clear the override.
- [x] Test both OS settings, a conflicting saved preference, blocked storage, invalid JSON and unavailable media queries. Check for a flash of the wrong theme on reload.

## 09 Back

**Navigation · Frontend**

**Fixed.** Back and Cancel both return to the triggering control and scroll position. They discard the unsaved form without a second prompt, consistent with the existing Cancel action. Saving keeps its existing destination.

[New Master Bracket and New Template][create] share one form. [The bracket list][brackets] opens it using local state. The existing Cancel callback already returns to the list.

- [x] Add **← Back to Brackets** above both forms, including brackets started from a template. Reuse the callback so direct visits work even without previous browser history. Keep Cancel consistent with Back.
- [x] Return to the originating list position and restore focus to New Bracket, New Template or Use Template. Both controls must avoid submitting the form and respect a save in progress.
- [x] Verify keyboard and mobile navigation with an empty and a partially filled form. Decide whether edited drafts merit a discard prompt. A successful save keeps its current destination.

## 10 Platforms

**Feature · Frontend and Backend · Uses [Platforms & Stores](#28-platforms-and-stores)**

**Implemented.** The six existing fields and four additions use the [registry](platforms-and-stores.md). The browser checks cover handles, links, punctuation, reloads, edits and clearing. Disabled fields retain saved values. Sharing is a separate member choice.

Replace the [fixed Profile list][platforms] and [server allowlist](../Controllers/ProfileController.cs) with the same admin configuration. Enable **Show on Profile** for the six existing services and the four additions below during migration. Leave it off for newly imported labels. Allow profile-only services such as Discord and Plex without putting them in store filters.

| Display label | Proposed API key | Field hint |
| --- | --- | --- |
| Nintendo | `nintendo` | Friend code or handle |
| Epic Games | `epic` | Epic display name |
| Meta | `meta` | Meta Horizon username |
| Battle.net | `battlenet` | BattleTag including the # suffix |

- [x] Support handle only, optional profile URL, both or neither. Preserve punctuation and leading zeros. Offer Copy for codes and handles. Show Open Profile only for a valid supplied URL.
- [x] Verify save, reload, edit and clear for each platform. Preserve URL checks, revision conflicts and rejection of unknown keys. Test a rename and a disabled field while editing another handle. A save must preserve hidden handles so re-enabling the field restores them. Cover [profile API tests][api-tests] and [browser tests][browser].
- [x] Keep these fields independent of library and quote identities. **Show on Profile** makes the field available to its owner. Sharing a handle with other members requires the [member's own opt-in](#13-account-linking) and an enabled field.

## 11 Avatars

**Configuration investigation · Authentik, Docker and Frontend**

**Configuration research and application support complete.** [Authentik findings and rollout steps](avatars.md) cover a local 2026.11.1 source check, two simulated clients and fresh OIDC sessions. A plain File prompt accepts arbitrary content and an untouched input can clear an avatar. Use a dedicated action and a trusted HTTPS URL. **Deployment checks pending.** The installed provider version, settings flow, mapping and a second live client could not be verified from the signed-out app.

**Manage the image in Authentik** so other applications can consume it. [NerdHub’s session](../Authentication/Access.cs) already maps the OIDC `picture` claim to `avatar`. [My Profile][profile] displays it and falls back to initials. The remaining question is what the deployed provider sends and whether the browser can load it.

- [x] Exercise the isolated File prompt, User Write stage, avatar resolution and both ID-token scope configurations.
- [ ] Confirm the deployed Authentik version and available user settings. Test a file field bound to a user attribute and configure that attribute as the avatar source using [Authentik’s avatar settings](https://docs.goauthentik.io/sys-mgmt/settings/).
- [ ] On the deployed provider, use an [OIDC scope mapping](https://docs.goauthentik.io/add-secure-apps/providers/property-mappings/) to emit an accessible HTTPS image URL as `picture`. Check the ID token path first. NerdHub currently has no explicit UserInfo fetch. Preserve existing group and account claims.
- [x] Link **Change Picture** to the configured Authentik settings page when available. Verify fresh sessions, a broken URL and initials. Document when a change appears and whether reauthentication is needed.
- [ ] Verify upload, replacement and removal with fresh sessions on NerdHub and another live OIDC client.

## 12 Sign Out

**Navigation · Frontend and Docker**

**Fixed.** Profile contains the only sign-out action. It survives a failed profile request and a failed logout can be retried. The shared sign-in helper verifies the Profile link, session identity and CSRF token.

The action already exists in [My Profile][profile] and [the global header][layout]. Remove the duplicate in the header on desktop and mobile.

- [x] Keep exactly one Sign Out on Profile for signed-in members and admins, even when profile data fails to load. Preserve Sign In, Profile and the admin menu. Open deployments keep their existing behavior.
- [x] Keep the current NerdHub session logout and return home. Show a recoverable error if logout fails. Signing out of every Authentik application would be a separate change.
- [x] Update [the shared sign-in helper][support] to wait for the signed-in Profile link and confirm session readiness. It currently waits for the header button. Verify both roles and the existing [profile logout test][features].

## 13 Account linking

**Feature · Backend, Frontend, Authentik and Docker · Two deliverables**

**Implemented with single-admin linking.** [Direct assignment, Authentik setup, sharing and rollback](account-linking.md). In **Admin → Accounts**, an administrator can link themselves or other people to existing Steam groups and Discord accounts in one review. The optional Authentik roster includes direct members before first sign-in. Member requests remain optional. A sign-in claim or a matching name alone never creates a link. Sharing starts private, with a preview and per-platform consent for everyone signed in to this installation. Members can withdraw consent for an individual hidden field or all fields. A narrower audience would require a separate policy. Admin edits check the reviewed IDs and reject stale mappings. Older API callers retain their existing update behavior. The restore drill replays the rollback twice.

Members need to manage the accounts NerdHub uses and find friends on other platforms. [ProfileController](../Controllers/ProfileController.cs) reads personal profiles by issuer and subject. [The account service](../Services/AccountConnections.cs) resolves primary accounts, alts and Discord-only rows. Members choose which profile handles other signed-in members can find.

**A. Manage linked accounts from My Profile**

- [x] Support requests, admin linking and disconnecting for Steam and Discord. Keep the signed-in [issuer and subject](https://openid.net/specs/openid-connect-core-1_0.html#ClaimStability) as the profile key. Require an administrator to confirm the person and the selected mapping. A typed handle or ID alone grants no account access.
- [x] Adopt existing mappings on an unambiguous verified match. Preserve Discord-only members, Steam primaries, alternate accounts, library ownership and quote bylines. Route inconsistent claims and duplicate ownership to Admin → Accounts. Show the effect of disconnecting before confirmation.
- [x] Test two users attempting to link the same account, a stale session and a member trying to edit another member’s mapping. Prevent silent transfers and role changes. Verify admin recovery, audit history and migration rollback with fixtures. Recheck Game Night, owner counts and Discord matching after relinking.

**B. Help members add friends**

- [x] Proposed default is private. Let members opt in per platform and preview what other signed-in members can see. Add a member lookup and a profile view with **Copy Handle** or **Open Profile** as appropriate. Confirm whether the audience is the entire installation or a narrower group.
- [x] Return only shared fields from a separate member-facing response. Keep email, OIDC identifiers, unshared handles and internal account records private. Verify with a second member and a signed-out browser. Removing visibility must also remove the field from the API.

## 14 Reassignment

**Data correction · Backend, Frontend and Discord**

**Implemented for single quotes and selections.** Each correction saves speakers, confirmed dialogue prefixes and audit history together. Removing the final speaker shows Unknown on Home, in the archive, on the poster and in Discord. The saved dialogue stays intact.

For a run of quotes, use **Edit Quotes → Reassign Selected**. The [selection](../Controllers/BulkQuoteReassignmentController.cs) spans pages and honors individual exceptions. Choose the exact, case-sensitive stored name. Replacing `Me` with `Bailey` keeps `Charlie` on a shared quote and leaves the submitter, aliases, unselected quotes and later additions alone. The preview counts skipped quotes and combined names, and flags ambiguous dialogue. Updating exact dialogue labels is optional. Confirm within ten minutes. A stale selection needs a new review. If a quote changes during the save, NerdHub reports the conflict.

The MongoDB storage drill verified 3,301 shared replacements, their audit entries, a case mismatch and an archived exception. It also checked a single correction after duplicate Discord capture and alias undo.

An admin should be able to fix one attribution without renaming a speaker everywhere. [Merge Speakers](../Services/QuoteNames.cs) resolves aliases when reading. **Reassign Speakers must write the selected [quote document](../Models/Quote.cs) in MongoDB.** Treat “people” as the speakers. The person who logged the quote stays unchanged.

**Example.** Two quotes list Alex. An admin changes Alex to Sam in the first quote, which also includes Jo. The stored list becomes `["Sam", "Jo"]` for that quote alone. The second quote and future captures still use Alex.

- [x] Offer Reassign Speakers from Edit Quotes for active and archived entries. Show original and alias-resolved names. Support replacing, adding and removing speakers with a before/after preview and confirmation. Allow replacement on selected quotes with a separate preview and confirmation.
- [x] Add an admin-only write such as `PATCH /api/Quotes/{id}/speakers` with an expected revision. Validate and deduplicate names, reject stale edits and record the actor, time and previous values. Preserve the quote ID, submitter, Discord IDs, timestamp, archive state and unrelated aliases.
- [x] [Discord dialogue][dialogue] also embeds speaker labels in `quoteText`. Preview changes to exact line prefixes such as `Alex: "…"` and save confirmed label changes atomically with `quotedPersons`. Preserve spoken words, including names inside speech. Flag ambiguous lines for review.
- [x] Inspect the raw MongoDB record after saving and reloading. Undo an unrelated alias merge and reimport the same Discord message. The correction must persist. Verify grouping, counts, filters, permalinks, archived results, random quotes and the next daily response. Reject unauthorized edits.

## 15 View Library

**Visual polish · Frontend**

**Fixed.** All seven admin sections reuse the sliding underline. [Navigation tests][current-navigation] check hover, keyboard focus, both themes, reduced motion, unchanged bounds and first-tap navigation.

[Admin Dashboard][admin] uses a plain link to `/games`. The proposed animation is the existing sliding underline on [View All][home] and Back to Catalog.

- [x] Apply the shared [slide-link style][styles] to View Library across all admin sections. Keep its text, arrow and destination.
- [x] Compare hover and keyboard focus in both themes. Reduced motion shows the underline immediately. Touch navigation works on the first tap without layout movement.

## 16 Daily quote rotation

**Behavior change · Backend and Docker**

**Implemented.** MongoDB stores a UTC pick and cycle per website or guild. Home refreshes the quote at server midnight UTC, even with an incorrect device clock. A hidden tab waits until it becomes visible. Tests cover independent pools, concurrent readers, resuming a rotation, midnight, newly eligible entries, replacement, exhaustion and a single remaining quote. [Rotation details](../README.md#member-data-and-archive-scope).

Keep the midnight UTC reset. Give the website and each Discord server a separate shuffled rotation so each eligible quote gets a turn before any repeats. Today the backend scores quotes independently for each date, so a quote can win on consecutive days. A stable pool of 3,300 eligible quotes would take about nine years to cycle at one quote per day. [Daily quote endpoint](../Controllers/QuotesController.cs) · [Current selection logic](../Services/DailySelection.cs)

- [x] Persist the rotation and current UTC day's pick in MongoDB. Verify that simultaneous requests and app restarts return the same pick without consuming extra entries.
- [x] Mix newly added eligible quotes into the remaining rotation. Skip archived and deleted quotes. If today's pick becomes ineligible, replace it with the next eligible quote in that scope.
- [x] Reshuffle when the eligible pool is exhausted. Avoid repeating the previous pick at the boundary when another quote is available. Retain the existing no-quotes response and allow a single eligible quote to recur.
- [x] Test across midnight UTC with independent website and Discord pools. Verify that every eligible ID appears once before the next cycle begins. Cover concurrent requests, restarts, new quotes, archival and deletion. [API tests][api-tests]

## 17 Sign-in destination

**High priority · Backend and Frontend**

**Fixed.** A validated local path, query and hash survive the OIDC round trip. Malformed game and bracket IDs return to Home. A denied sign-in returns to the original destination for retry. A fresh browser opens the requested quote permalink after retry and restricted routes still check access.

I opened a shared quote while signed out, signed in and landed on Home. The [login handler](../Authentication/Access.cs) currently sets the return path to `/`.

- [x] Carry the requested local path, query and fragment through sign-in from the header and the page prompt. Accept only valid in-app destinations and fall back to Home for invalid or external destinations.
- [x] Verify quote permalinks, filtered lists, brackets and admin deep links. Recheck access on arrival so members see the appropriate access message for restricted pages. Test a canceled sign-in and a retry.

## 18 Game Night drafts

**High priority · Frontend**

**Implemented.** History holds a random reference. The tab keeps the private group, status, filters and picks in memory for that session. Returning reruns the search and rechecks picks across pages. Only Save or Replace writes the shared shortlist. [Return tests][current-returns].

After selecting two players and shortlisting a match, I opened its game page. Browser Back returned to zero players and an empty draft.

- [x] Restore the group, [current filters](#27-game-night-filters), results page, unsaved shortlist and scroll position when returning to [Game Night][planner]. Provide **Back to Game Night** on the game page when it was opened from the planner.
- [x] Keep the draft private to the current session. Recheck matches if availability changes and flag any affected picks. Only an explicit Save or Replace action publishes the group shortlist.
- [x] Test both Back controls, two consecutive detail visits and signing out before returning. Verify that a different member cannot inherit the draft.

## 19 Returning from game details

**High priority · Frontend**

**Fixed.** The game link returns to its originating view. Section jumps replace the current detail history entry. Direct visits use the catalog fallback. The [return tests][current-returns] and [app 550 scenario][current-aliases] cover restored searches, focus, filtered wishlists, planner drafts and the achievements jump. The tests include repeated wishlist IDs, delayed target settings and edited titles that moved between pages. If an edit removes the last Manage Games page, the first page explains the change.

Returning from a game reset a filtered Deals & Overlap view to By Account and cleared Manage Games search results. The [game page][details] offers Back to Catalog from both origins.

On the live site, opening Left 4 Dead 2 from the library and jumping to Achievements added a history entry. The first **Back to Catalog** click removed `#achievements` and left the game open. A second click returned to the catalog. The return handler calls `history.back()` even when the previous entry belongs to the same game.

- [x] Restore the originating [Wishlist view][wishlists], account, search, filters, page and scroll position. For [Manage Games][manage], restore the query, results page and focus to the game that was opened.
- [x] Give the return link a label that matches its destination. Use the catalog as the fallback for direct visits. Preserve normal browser history and modified clicks that open the link in another tab.
- [x] Search for Left 4 Dead 2, open the game, jump to Achievements and choose Back to Catalog once. Restore the filtered library, scroll position and focus in one action on desktop and mobile. Repeat with a game opened from a later batch and with a direct link to the achievements section.
- [x] Verify on desktop and mobile, including after a game edit changes search results. Recheck permissions before restoring any admin data.

## 20 Shared quote views

**Medium priority · Frontend**

**Fixed.** Shareable URLs include grouping alongside the view, sort and filters. Explicit URL values win over saved preferences. Individual permalinks stay independent of grouping. Number of Quotes still groups by person.

I copied a filtered Kanban URL grouped by Channel. A second tab showed the same quotes under Person. [The quote page][archive] saves grouping in browser history but omits it from the shared URL.

- [x] Include the selected grouping in shareable Grid, Table and Kanban URLs. Honor explicit URL state ahead of saved preferences. Keep existing links and individual quote permalinks working.
- [x] Open the link in a fresh browser and verify grouping, sort direction, filters and view match. Test Back, Forward, invalid values and Number of Quotes sorting, which currently requires Person grouping.

## 21 Catalog pricing

**High priority · Backend and Frontend · Applies to 01**

**Fixed.** The catalog decides which prices are current. Explicit expiration, failed refresh, region and currency checks apply across comparisons. Open wishlist comparisons follow catalog revisions and explicit expiry without a wishlist sync. An expired last page falls back to the nearest remaining page. A temporary failure marks prices unconfirmed and keeps the target draft available for retry. The separate 48-hour freshness rule remains for compatible alert delivery. The [pricing tests][current-prices] cover old sales, eligibility and target conflicts. The isolated price job confirmed 5,005 writes per source and retried only the simulated currency mismatch.

**The catalog price update is authoritative.** Wishlist sync determines who wants a game and when their list synced. The catalog determines the offer, discount, sale status, currency and expiry for that edition, store and region.

In the test library, Games listed a discounted price observed in 2024. Wishlists displayed the same price as older and excluded it from On Sale or Free. [Wishlist deals](../Services/WishlistDeals.cs) already reads [catalog offers](../Services/GameOffers.cs), then applies an additional 48-hour check in [the sales filter](../Controllers/WishlistDealsController.cs).

- [x] Use the catalog's current-offer rules for cards, details, storefronts, Wishlist deals and sale filters. Remove the independent Wishlist age cutoff from sale eligibility. Display the price observation time separately from the wishlist sync time.
- [x] Verify a price update reaches Wishlists without another wishlist sync. Syncing a wishlist must never replace or invalidate the latest catalog price. Test a sale older than 48 hours that the catalog still considers current.
- [x] Honor expired offers, failed refreshes, last-known prices, free games and regional mismatches consistently. Keep alert delivery checks for compatibility and freshness separate from the price shown to users. Document the delivery rule beside the target editor.

## 22 Edit price targets

**Medium priority · Frontend and Backend**

**Implemented.** Both views use the same amount editor. The tests cover a full 50-target list, invalid amounts, Cancel, failed and delayed saves, conflicting changes, reloads and a region change. Quiet hours and unrelated entries remain intact. The wishlist tabs wait for pending saves so a second view cannot load a stale target mid-save.

**Delivery.** “NerdHub Inbox” meant the member’s private list on the Price Alerts page. The heading is now **My Price Alerts**. Enable alerts and save to collect up to 100 recent matches. The worker checks prices every ten minutes and on save. Delivery requires a compatible, current offer at or below the target observed within 48 hours. Quiet hours apply to the website and the bot.

For private Discord messages, [link Discord](account-linking.md) first. Under **Wishlists → Price Alerts**, check **Enable Price Alerts** and **Send Discord DMs**, then **Save Preferences**. The [delivery service](../Services/DiscordPriceAlerts.cs) rechecks the account and current price before dispatch. The bot groups new matches in a private digest and never posts them in a channel. Existing website alerts are not replayed. Opting out, blocking delivery, disconnecting or revoking the link stops DMs while preserving web alerts and targets. Reconnecting requires fresh consent. A message already handed to Discord may still arrive.

After setting a target under Deals & Overlap, I could only remove it under Price Alerts. Allow editing an existing amount directly in [Price Alerts][alerts] using the same validation and save behavior as [Deals & Overlap][deals].

- [x] Show Edit, Save and Cancel beside the target. Keep its game, currency, delivery settings, quiet hours and other targets intact. Allow edits at the 50-target limit.
- [x] Verify both tabs and a reload show the updated amount. Test invalid amounts, cancellation, a failed save, a conflicting edit and a store region change.

## 23 Owner privacy

**First priority · Backend, Frontend and Docker**

**Fixed first.** With OIDC enabled, guest responses keep aggregate counts and exclude personal data. The shared directory and person filters require member access. [Browser tests][current-privacy] cover both widths, query and preference cleanup, offline cross-tab sign-out, lost cookies and Back. Cached links, preloads, filters and history verify the session before showing private content. A failed background check preserves the active form. Passive polling no longer extends idle sessions. Without OIDC the existing trusted-network member and admin policy applies to the library and planner. Personal profiles, links and the opt-in directory always require individual sign-in.

Signed-out visitors may see **how many people own a game**. Require sign-in to see **who owns it** or filter by a particular member. On the live site, I could expand featured owner lists, open All Owners, and see owner links and per-player activity on game pages while signed out.

- [x] Return the existing server-side owner count through [CatalogCard](../Models/CatalogCard.cs) and the game detail response, including manual owners and existing alternate-account and merged-edition rules. [GameCard][card] currently counts IDs and names in the browser. Show a plain count on featured games, library cards and details. Keep owner-count sorting and **2+ Owners** available.
- [x] Hide individual owner lists, names, links, player activity, personal achievement progress, All Owners options and owner filter chips while signed out. Skip the associated requests. Keep non-personal filters usable.
- [x] Enforce privacy in [catalog results, featured games and facets](../Controllers/CatalogController.cs), [Steam game details and playtime](../Controllers/GamesController.cs) and [game details by internal ID](../Controllers/ManualGamesController.cs). Guest responses must omit names, account IDs, manual owner data, per-user map keys, owner platforms and individual activity. Require authentication for the owner directory and person-specific queries. Keep the existing [achievement progress guard](../Controllers/SteamSocialController.cs), which already showed a sign-in prompt in the live review.
- [x] Handle saved filters and links using either `owner` or `owners`. Signed-out requests must never reveal a person's library through result counts or filtered titles. Clear private data on logout and session expiry, including cached results and browser Back.
- [x] Test anonymous, member and admin views with fixture identities across desktop and mobile. Inspect response bodies as well as rendered controls. Warm the facet cache as a member, then request it anonymously and repeat in reverse order. Confirm the same aggregate counts before and after sign-in, including zero and one owner. Cover the existing trusted-network mode explicitly when deciding how to support deployments without OIDC.

### Schedule Game Night

During the live review, [Game Night](https://hub.thenerds.cc/game-night) showed **Sign In to Continue** and zero player controls while signed out. The [page][game-night] already checks access. The [planner][planner] loads players from the same owner directory as the catalog. Protect the directory alongside the page.

- [x] Require sign-in for browser access to Schedule Game Night. Hide the Home, Games menu and game detail entry points for guests. Opening `/game-night` directly should show the sign-in prompt before loading players, matches or the group shortlist. Return members to the planner [after sign-in](#17-sign-in-destination).
- [x] Test the shared player directory and the existing [plan and shortlist authorization](../Controllers/GameNightController.cs) with signed-out, expired and signed-in sessions. Clear the roster, results, owner names, hosts, buyers and [draft](#18-game-night-drafts) on logout or session expiry. Preserve authenticated Discord access to the shared shortlist.

## 24 Mobile Party Play filters

**High priority · Frontend and Docker**

**Fixed.** Only the sheet body scrolls. Party Play uses its content height. Responsive tests cover both reported sizes with and without the owner filter, field visibility, touch and keyboard access.

Open Games → Filters & Sort on a phone. At 375 × 667 CSS pixels, Party Play had 39 pixels of height for 318 pixels of content and overlapped All Tags. At 390 × 844 it had 72 pixels. The [mobile sheet][library] and the nested [Party Play fieldset][games] both match the scroll rule for `.filter-sheet .control-stack` in [catalog.css][styles].

- [x] Let the sheet body scroll as a whole. Give Party Play enough height for Number of Players, Connection Type, Play Mode, Single Copy and Crossplay. Keep the sheet heading and Close button reachable.
- [x] At both reported sizes, scroll to and change each control using touch and keyboard. Verify the focused field is visible, All Tags opens without overlap and Clear Filters remains accessible. Recheck with the owner filter present and hidden.
- [x] Extend the [responsive tests][responsive] to catch clipping inside the fieldset. Check the shared Quotes filter sheet and desktop sidebar for regressions.

## 25 Game search aliases

**Feature · Frontend and Backend · Part of [Edit Game](#03-game-editor)**

**Implemented.** An edition accepts up to 32 unique aliases of 200 characters. Catalog and Manage Games searches use the same matcher. Names and exact app IDs remain searchable. [Alias tests][current-aliases] use local fixtures. No production alias was inserted.

Searching the live catalog for **L4D2** returned zero matches. **Left 4 Dead 2** returned the game. Let an admin open that game, choose **Edit Game**, enter `L4D2` under **Search Aliases** and save. Members and visitors can then find it using either name. The card and detail page continue to display **Left 4 Dead 2**.

- [x] In [Edit Game][editor], support adding, editing and removing multiple aliases per game. Show the saved list on reopen. Trim whitespace, ignore blank entries and prevent case-insensitive duplicates within a game. Cancel discards draft changes.
- [x] Persist aliases through the [admin details update](../Controllers/ManualGamesController.cs) with the existing revision check. Treat a missing list as empty for older records. Preserve aliases across provider refreshes, imports and title changes.
- [x] Match configured aliases case-insensitively in [catalog search](../Controllers/CatalogController.cs), including [Manage Games][manage]. Preserve exact Steam App ID lookup, active filters, pagination and counts. Return each merged title once even if several aliases match. If distinct games share an alias, show all matching games.
- [x] Verify that saving `L4D2` makes `l4d2` searchable after reload and that removing it takes effect immediately. Check that the full title and Steam App ID 550 still work, a regular member cannot change aliases and a stale edit cannot overwrite another admin's changes.

## 26 Playnite platform and store labels

**Follow-up to [Storefronts](#01-storefronts) · Frontend and Backend · Uses [Platforms & Stores](#28-platforms-and-stores)**

**Implemented and checked against the public catalog.** The [live Minecraft comparison](storefronts/README.md#live-comparison-on-29-december-2026) found three Windows records grouped under one game. Both links led to PC product `9PJ8266BHFWN`. The Xbox 360 edition has its own product. The local [label and store rules](platforms-and-stores.md#review-an-import) give the PC edition a single purchase destination and keep the original Xbox or Meta source available for review. The editor uses the same destination. No live record was changed.

Minecraft displayed **PC (Windows) · Xbox** in the live library. [Playnite import](../Controllers/PlayniteImportController.cs) stores the platform and library source separately. [Game cards][card] and [game details][details] join those fields into one label, which makes an Xbox library source look like a second supported platform.

- [x] Review live Minecraft on the card, game header, editions list and [Storefronts panel][stores]. Confirm the stored platform, source and product evidence.
- [x] In an isolated catalog, configure **PC** on the card and **Windows** in system details through the admin screen. Keep verified listings under Storefronts and the raw source available for import review. Apply the same configuration to every matching import.
- [x] Use the [storefront mapping](../Models/Storefront.cs) and edition evidence to distinguish a PC listing from an Xbox console listing. An Xbox library source alone establishes neither console support nor a purchase link. Show a distinct Xbox console row only when supported by listing data.
- [x] Test PC games imported from Xbox, GOG and Epic, an actual Xbox console edition, a merged title and an unknown source. Check existing records and repeat imports. Preserve source IDs, ownership, playtime, manual edits and Game Night compatibility.

## 27 Game Night filters

**Usability · Frontend and Backend · Requires [member access](#23-owner-privacy)**

**Implemented.** The browser sends no OS restriction. Confirmed and unverified is the default, with independent crossplay consent. Mod restrictions force confirmed matches and preserve the previous status. The API filters before paging and rechecks picks before sharing. Legacy callers can still send systems and the previous flag.

Remove **Required Systems** and the Windows, Mac and Linux checkboxes from Schedule Game Night. This group plays on Windows or uses Proton on Linux. A native Linux requirement can exclude Windows games the group plays through Proton.

**Party Play Status dropdown** for the [planner][planner]

| Choice | Results |
| --- | --- |
| **Confirmed & Unverified (default)** | Confirmed matches first, then shared games whose multiplayer support or group size still needs review. |
| Confirmed Only | Reviewed multiplayer modes that meet the group's requirements. |
| Unverified Only | Only shared games awaiting Party Play review, useful when the group wants to try something new. |

- [x] Submit searches and shortlists without an OS restriction. Ignore obsolete system selections when restoring drafts. Verify that a Windows-only game which otherwise matches the group still appears. Preserve system metadata in game details and the existing API behavior for callers that supply systems.
- [x] Replace **Include Unverified Games** with the status dropdown. Verify that a new Game Night opens with **Confirmed & Unverified** selected and the first search lists confirmed matches first. Restore an explicit selection when reopening a draft.
- [x] Keep **Include Unverified Crossplay** as a separate opt-in, off by default. A confirmed multiplayer game can still have unknown compatibility between stores.
- [x] Populate **Store or Platform** from [Platforms & Stores](#28-platforms-and-stores). Search by name or alias and show each active match once. Keep **Any** as the default and omit profile-only services.
- [x] Respect the [matching rules](../Services/PartyPlanner.cs). Exclude confirmed solo titles from unverified results. When Mods Only or No Mods is selected, show Confirmed Only and explain that unreviewed games lack mod information. Restore the previous status when the mod restriction is cleared.
- [x] Apply the status before [pagination and shortlist validation](../Controllers/GameNightController.cs). Check counts, empty states, saved drafts and the order of mixed results. Update [planner browser coverage][responsive] for all three choices, desktop and mobile.

## 28 Platforms and stores

**Feature · Backend, Frontend and Discord · Supports [Storefronts](#01-storefronts), [Profile](#10-platforms) and [Playnite labels](#26-playnite-platform-and-store-labels)**

**Implemented and upgrade-tested.** [Registry migration, recovery and Discord rollout](platforms-and-stores.md). The upgrade from `v2026.12.23.203035-51491743875.1` preserved 5,000 imports and six profile fields on a disposable database. The first scan produced 10,002 observations. Restart skipped that scan. An intentionally removed EGS alias stayed unmapped through rescans and recovery. References in saved provider defaults also prevent deleting an entry needed for Restore. The empty registry survived app and database recreation. Re-register Discord commands once in their existing scope when deploying the updated bot.

**[Admin][admin] → Platforms & Stores is the single source for platform names, stores and aliases.** An admin can add, rename, reorder, hide, restore or retire any entry and manage every alias without editing code, deploying or restarting. Store the configuration in the database. Remove all hardcoded runtime lists, special cases keyed by display name and fallback aliases across the app.

### What an admin can do

Open **All** to search every original spelling, including hidden values. **Needs Review** shows unfamiliar or ambiguous imports. Show the type, current mapping, number of affected games and example titles. Let an admin create an entry, map a spelling to one, change the mapping or leave it unresolved. Keep raw import details in Admin.

| Example | Admin decision | Expected result |
| --- | --- | --- |
| Playnite platform `PC (Windows)` and source `Xbox` | Set the card label to **PC**, retain **Windows** in system details and record **Xbox** as the library source. | The PC copy stays distinct from a console edition. A purchase link still needs a verified listing. |
| `EGS`, `Epic` and `Epic Games Store` | Map the spellings to one store. | Each picker shows one choice. Searching any alias finds it. Reimporting preserves each original game ID. |
| `PS4` and `PS5` | Put both under PlayStation while keeping separate platform IDs. | A shared group or display name never grants crossplay. |

- [x] Configure platform, library source, storefront and profile roles independently. Edit labels by context, groups, ordering, visibility in pickers, **Show on Profile**, profile field hints and aliases. Allow source mappings to depend on platform when a source spans PC and console. Keep [per-game search aliases](#25-game-search-aliases) in Edit Game.
- [x] Preview affected games and compatibility changes before saving. Reject conflicting aliases within the same context after normalization. Allow undo and removal of unused entries. Preserve referenced IDs on retirement. Enforce admin access and reject stale edits on the server.

### Replace the hardcoding

- [x] Collect the existing configuration once from game and ownership records, [editor suggestions][editor], [profile keys][platforms] and the 40 normalized spellings for 15 names in [original StoreNames](https://github.com/TheNerdsHub/NerdHub-Backend/blob/37f949e/Models/StoreNames.cs). Give entries stable IDs. Preserve existing matches and handles. Remove the alias switch after migration. Use editable starter data for new installations only.
- [x] Capture every distinct nonblank `Platforms` and `Sources` value from a valid [Playnite export](../Controllers/PlayniteImportController.cs) before skipping or combining rows. Steam rows currently lose their platform label on write. Offer **Scan labels only** for older CSVs without importing games, changing ownership or updating playtime. Repeated scans must leave mappings and counts intact. New spellings go to review without blocking import.
- [x] Replace fixed choices, field hints and validation lists in [Add Game][manual-game], [Edit Game][editor], [game details][details], [Party Play][party-settings], [Game Night](#27-game-night-filters), [Profile][profile] and its [API](../Controllers/ProfileController.cs). Replace the [three-system limit and allowlist](../Models/PartyPlay.cs) with configured supported systems. Keep the removed OS buttons out of Game Night.
- [x] Resolve aliases through one backend service for catalog filters, manual owner checks, [Game Night](../Services/PartyPlanner.cs), [Discord shared games][shared-game], [Wishlists](../Services/WishlistDeals.cs) and [price alerts](../Services/PriceAlerts.cs). Compare stable IDs. Keep external API formats, URL validation and [import identities](../Services/LibraryGame.cs) independent of editable names.
- [x] Move [store mapping rules](../Models/Storefront.cs), [storefront groups and priorities][stores], [price provider platform mappings](../Services/StorePrices.cs) and [merge suggestion suffixes](../Services/GameMergeSuggestions.cs) into the admin screen. Remove the [fixed storefront group type][game-service]. Changing a label must never merge games, alter provider IDs or change [price authority](#21-catalog-pricing).

### Prove the admin screen controls the list

- [x] Using only Admin, add a previously unknown platform and alias, enable it on Profile, change the display name, then disable it. Verify each change across existing games, filters and profile fields without a deploy.
- [x] Remove the original `EGS` alias, restart, upgrade and rescan a CSV containing `EGS`. Confirm it is still unmapped and available for review. Test an intentionally empty list and a failed load separately. Show an empty state for the first and a retry for the second. Neither can restore compiled defaults.
- [x] Extend [import](../Tests/PlayniteImportTests.cs), [planner](../Tests/PartyPlannerTests.cs), [store price](../Tests/StorePricesTests.cs) and [Wishlist tests](../Tests/WishlistDealsTests.cs). Cover the examples above, duplicate rows, missing platform columns and renaming a store with active alerts. Verify no duplicate copies or notifications, no lost handles or playtime and no change to [owner privacy](#23-owner-privacy).

[game-service]: https://github.com/TheNerdsHub/NerdHub-Frontend/blob/b060ef2/src/lib/game-service.ts
[manual-game]: https://github.com/TheNerdsHub/NerdHub-Frontend/blob/b060ef2/src/routes/admin/ManualGame.svelte
[party-settings]: https://github.com/TheNerdsHub/NerdHub-Frontend/blob/b060ef2/src/routes/admin/PartySettings.svelte
[shared-game]: https://github.com/TheNerdsHub/NerdHub-Discord/blob/ec03728/src/commands/games/sharedGame.ts
[game-night]: https://github.com/TheNerdsHub/NerdHub-Frontend/blob/b060ef2/src/routes/game-night/+page.svelte
[library]: https://github.com/TheNerdsHub/NerdHub-Frontend/blob/b060ef2/src/lib/ui/Library.svelte
[games]: https://github.com/TheNerdsHub/NerdHub-Frontend/blob/b060ef2/src/routes/games/+page.svelte
[responsive]: https://github.com/TheNerdsHub/NerdHub-Docker/blob/3a55bef/tests/e2e/responsive.spec.mjs
[planner]: https://github.com/TheNerdsHub/NerdHub-Frontend/blob/b060ef2/src/routes/game-night/Planner.svelte
[wishlists]: https://github.com/TheNerdsHub/NerdHub-Frontend/blob/b060ef2/src/routes/wishlists/+page.svelte
[manage]: https://github.com/TheNerdsHub/NerdHub-Frontend/blob/b060ef2/src/routes/admin/ManageGames.svelte
[alerts]: https://github.com/TheNerdsHub/NerdHub-Frontend/blob/b060ef2/src/routes/wishlists/Alerts.svelte
[deals]: https://github.com/TheNerdsHub/NerdHub-Frontend/blob/b060ef2/src/routes/wishlists/Deals.svelte
[details]: https://github.com/TheNerdsHub/NerdHub-Frontend/blob/b060ef2/src/routes/games/%5BgameId%5D/+page.svelte
[stores]: https://github.com/TheNerdsHub/NerdHub-Frontend/blob/b060ef2/src/routes/games/%5BgameId%5D/Storefronts.svelte
[card]: https://github.com/TheNerdsHub/NerdHub-Frontend/blob/b060ef2/src/lib/ui/GameCard.svelte
[editor]: https://github.com/TheNerdsHub/NerdHub-Frontend/blob/b060ef2/src/routes/games/%5BgameId%5D/GameEditor.svelte
[proxy]: https://github.com/TheNerdsHub/NerdHub-Frontend/blob/b060ef2/src/lib/get-proxy-image.ts
[compose]: https://github.com/TheNerdsHub/NerdHub-Docker/blob/3a55bef/docker-compose.yml
[daily]: https://github.com/TheNerdsHub/NerdHub-Discord/blob/ec03728/src/commands/quotes/quoteOfTheDay.ts
[dialogue]: https://github.com/TheNerdsHub/NerdHub-Discord/blob/ec03728/src/lib/quote-text.ts
[archive]: https://github.com/TheNerdsHub/NerdHub-Frontend/blob/b060ef2/src/routes/quotes/Archive.svelte
[grid]: https://github.com/TheNerdsHub/NerdHub-Frontend/blob/b060ef2/src/lib/ui/InfiniteGrid.svelte
[frontend-readme]: https://github.com/TheNerdsHub/NerdHub-Frontend/blob/b060ef2/README.md
[layout]: https://github.com/TheNerdsHub/NerdHub-Frontend/blob/b060ef2/src/routes/+layout.svelte
[create]: https://github.com/TheNerdsHub/NerdHub-Frontend/blob/b060ef2/src/routes/brackets/Create.svelte
[brackets]: https://github.com/TheNerdsHub/NerdHub-Frontend/blob/b060ef2/src/routes/brackets/+page.svelte
[platforms]: https://github.com/TheNerdsHub/NerdHub-Frontend/blob/b060ef2/src/lib/profile.ts
[profile]: https://github.com/TheNerdsHub/NerdHub-Frontend/blob/b060ef2/src/routes/profile/+page.svelte
[admin]: https://github.com/TheNerdsHub/NerdHub-Frontend/blob/b060ef2/src/routes/admin/AdminConsole.svelte
[home]: https://github.com/TheNerdsHub/NerdHub-Frontend/blob/b060ef2/src/routes/+page.svelte
[styles]: https://github.com/TheNerdsHub/NerdHub-Frontend/blob/b060ef2/src/routes/catalog.css
[features]: https://github.com/TheNerdsHub/NerdHub-Docker/blob/3a55bef/tests/e2e/frontend-features.spec.mjs
[quote-tests]: https://github.com/TheNerdsHub/NerdHub-Docker/blob/3a55bef/tests/e2e/quote-library.spec.mjs
[api-tests]: https://github.com/TheNerdsHub/NerdHub-Docker/blob/3a55bef/tests/e2e/api.spec.mjs
[browser]: https://github.com/TheNerdsHub/NerdHub-Docker/blob/3a55bef/tests/e2e/browser.spec.mjs
[support]: https://github.com/TheNerdsHub/NerdHub-Docker/blob/3a55bef/tests/e2e/support.mjs

[current-quotes]: https://github.com/TheNerdsHub/NerdHub-Docker/blob/main/tests/e2e/quote-library.spec.mjs
[current-navigation]: https://github.com/TheNerdsHub/NerdHub-Docker/blob/main/tests/e2e/navigation.spec.mjs
[current-returns]: https://github.com/TheNerdsHub/NerdHub-Docker/blob/main/tests/e2e/returns.spec.mjs
[current-aliases]: https://github.com/TheNerdsHub/NerdHub-Docker/blob/main/tests/e2e/aliases.spec.mjs
[current-prices]: https://github.com/TheNerdsHub/NerdHub-Docker/blob/main/tests/e2e/acquisition.spec.mjs
[current-privacy]: https://github.com/TheNerdsHub/NerdHub-Docker/blob/main/tests/e2e/privacy.spec.mjs
