# Platforms and stores

Use **Admin → Platforms & Stores** to manage names, aliases and picker choices.
The same configuration drives the catalog, Party Play, Game Night, My Profile,
Discord game filters, price matching and merge suggestions.

## Populate games

Run **Match Steam Games to IGDB** in this panel to fill missing associations by Steam App ID. Then choose **All IGDB matches → Refresh Platform & Storefront Availability** to cover older links. Both tasks support schedules. **Review Steam Games for IGDB** takes you to the [edition review queue](metadata-flow.md#steam-matching-and-review). Use **Needs Review** in this panel for unfamiliar platform labels and aliases.

## First upgrade

On first start, NerdHub creates the `registry` document in
`NH-Games.platforms` if it is absent. It imports the old choices, storefront
rules, profile keys and 40 legacy spellings. It records existing game and
ownership labels in `NH-Games.platformObservations` and marks the collection
pass complete. This work leaves game IDs, owner records, playtime, profile
handles and prices in place. Include both collections in database backups.

If the first collection pass was interrupted, the next start collects the
labels again and preserves the existing entries. Once the `collected`
marker is set, restart skips this scan. The admin review page still checks
current records alongside the saved observations.

An empty entries array is a saved decision. Restarts and upgrades leave
it empty. A failed database read cannot create a new configuration.
If a browser request fails, use **Retry**.
Deleting the registry document would make the next startup treat the
installation as new.

On the first upgrade with platform icons, NerdHub updates recognized entries
in the current and previous configurations. The update adds platform families,
icons, unclaimed store spellings and product domains. It adds Android and
iOS platform entries where the corresponding mobile stores are active and
those platform names are still free. A changed registry advances by one
revision. Existing aliases, custom domains, removed stores and saved
storefront groups stay in place. The `availabilityConfigured` marker keeps
later restarts from reapplying defaults after an administrator clears a
group, removes a mapping or chooses text only.

The profile update adds Riot as a profile-only service and enables the
existing Ubisoft Connect store on profiles. It applies once to the active
registry and its undo snapshot. It skips registries with no active profile
fields, leaves removed or retired stores alone and respects existing Riot
entries. If Ubisoft was disabled after members saved handles, it stays
disabled. Review **Show on Profile** before enabling it again. Members'
saved handles and sharing choices stay in place.

## Group platforms on game cards

1. Open **Admin → Platforms & Stores**, then edit a store or platform.
   Under **Platform Availability**, select an **Availability Group** or
   enter a new group name. Use the same name to show several entries once.
   For example, PlayStation 4 and PlayStation 5 can share **PlayStation**.
2. Select a **Platform Icon** or **Text only**. Check the card preview and
   the list of other entries sharing that icon. An icon change applies to
   the whole active group.
3. Choose **Preview Changes**, check the affected games and **Confirm
   Save**. Changes appear in the catalog and its **Available on** filter.
   Use **Undo Last Change** if needed.

Leaving the group blank on a platform or supported system uses its card
label or display name. Leave it blank on a store-only entry if a link
cannot tell you what hardware runs the game. **Storefront Group** controls
where a seller appears on the game page. For example, Google Play can
appear under **Mobile** and contribute **Android** to the card.

Platform families do not combine ownership records or establish crossplay.
Use Party Play to confirm which copies work together.

## Review an import

1. For older Playnite libraries, open **Admin → Imports → Playnite Import**
   and choose **Scan Labels Only**. This accepts an English CSV with **Name**
   and either **Platforms** or **Sources**. Including **Game Id** gives the
   most accurate counts. Without an ID, scans group by source and title.
   Scans leave games, ownership and playtime unchanged.
2. Open **Needs Review** to find unknown spellings, including saved IGDB
   platform names, or labels that need a platform to disambiguate them.
   **All** also includes hidden entries.
   Counts and example titles can include skipped rows and historical scans.
   Repeating the same scan retains each observation once.
3. Choose **Map**, **Change Mapping** or **Create Entry**. An unresolved
   spelling can stay in review. A scan never creates a profile field or
   reinstates an alias. General aliases apply to each enabled role. A
   platform-specific source or store mapping takes precedence for that
   platform. Matching ignores case, whitespace, periods, underscores and
   hyphens.
4. Choose **Preview Changes**, inspect affected games, compatibility and
   handles, then **Confirm Save**. Another admin's save invalidates the
   preview. Reload and review the current revision if this happens.
   **Undo Last Change** previews the previous configuration.

For a PC copy imported from the Xbox library, map `PC (Windows)` to
**Windows** and use **PC** as the card label. Keep Xbox as the library
source. A verified listing still needs product or URL evidence. An Xbox
source alone does not indicate console support. Grouping PS4 and PS5 under
PlayStation keeps their individual IDs and compatibility decisions. The
[live Minecraft comparison](storefronts/README.md#live-comparison-on-29-december-2026)
shows how an Xbox website and a Microsoft Store product can point to the
same Windows edition.

The initial registry recognizes Playnite's manufacturer-prefixed labels for
PlayStation 3, 4 and 5, Xbox 360, Xbox One and Xbox Series. A combined label
such as `Microsoft Xbox 360, Microsoft Xbox One, Microsoft Xbox Series`
stays available for review. Mapping it to one generation could change
matching for other copies. An already saved registry keeps its own aliases.

Older records may infer a player's copy from the edition label. Editing
that label or linking Steam for the first time records the original copy
before changing the edition. Check the player's actual platforms in
**Edit Game** before adding or removing a copy.

## Edit a service

- Choose a stable lowercase ID once. Renaming retains the previous name as
  an editable alias. Previous storefront and system labels stay scoped to
  their original roles. Remove unwanted aliases explicitly after renaming.
- **Hide from Pickers** leaves existing references intact. **Show on
  Profile** is independent of picker visibility. It makes a field available
  to its owner, who can choose to share it with members. Disabling it
  preserves saved handles. Discord and Plex can be profile-only services.
- **Retire Entry** keeps existing references while removing the choice from
  pickers and Profile. **Remove Unused Entry** checks current references
  again on save. Saved provider defaults and excluded storefront IDs also
  count, even if an override clears a label or link. Keep **Storefront**
  enabled on a referenced store so saved links, exclusions and prices can
  still be resolved. Use **Retire Entry** to stop offering it for new links.
- **Provider and Merge Rules** controls store domains, pricing eligibility,
  provider platform names and the suffixes used to suggest possible merges.
  Suggestions require an explicit merge. Provider IDs and Playnite import
  identities remain independent of editable labels.

## Deployment notes

Before upgrading, back up the database and deploy the new API across all
replicas together. A build that predates platform icons may fail to read
the upgraded registry. Keep the matching frontend and Discord bot.
Re-register the bot commands once in their existing guild or global scope to turn on
autocomplete for `/randomgame platform` and `/sharedgame store`. Later
registry edits need no Discord registration, restart or deployment.

The API publishes a validated revision after saving. Other replicas recheck
the database every 30 seconds. Preview tokens last ten minutes in the API
process that generated them. On multi-replica deployments, route preview
and confirmation to the same process. An expired or missing token requires
a new preview.

To rehearse the upgrade, run `./tests/e2e/run.sh --platform-upgrade` from
the NerdHub-Docker checkout. It uses a disposable database, recreates both
containers and verifies alias removal, repeat scans, an intentionally
empty list and migration of saved groups and icons. Read
`platform-upgrade.log` in the test artifacts for startup and memory
measurements.
