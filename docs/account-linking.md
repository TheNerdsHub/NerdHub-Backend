# Linking Steam and Discord accounts

NerdHub keeps two separate choices in **My Profile**. A verified link connects a signed-in profile to an existing account in **Admin → Accounts**. Sharing a platform publishes the display name and the selected handle or URL to other signed-in members. Both choices start off empty. Neither one changes sign-in, admin roles, library ownership, Steam sync, Game Night or Discord quote attribution.

## Connect an account

1. In **My Profile → Linked Accounts**, choose **Connect Steam** or **Connect Discord**. Check the numeric ID, even if NerdHub suggests one from sign-in. A Steam ID has 17 digits.
2. Choose **Verify**. Send the displayed code privately to an administrator **from that exact Steam or Discord account**. The code expires in 24 hours. Never send a password, login code, cookie or ID token. NerdHub does not send messages on your behalf.
3. Choose **Refresh Links** after review. Cancel an incorrect or expired request and start again. Approving Steam shows its primary and alternates. Discord needs a separate verification, even if its ID already appears in the same admin mapping. A Discord-only member can connect without a Steam library.
4. To remove a profile link, choose **Disconnect**, review its effects and confirm. Reconnecting requires another review. Other verified links stay in place. If two links use the same group, the remaining link still reserves that group. To withdraw a shared handle, change its visibility separately.

A verified Steam link lets **Games → Add Game** offer your primary account as the owner. Uncheck **Add me as an owner** to submit without adding yourself. Disconnecting keeps existing ownership records intact.

A verified Discord link lets you opt in under **Wishlists → Price Alerts → Send Discord DMs**. Verification alone never subscribes you. Disconnecting or revoking Discord clears pending messages and stops DMs. Your targets and **My Price Alerts** stay on the website. A message that the bot has already handed to Discord may still arrive. After reconnecting, opt in again if you want messages.

## Verify and recover a link

1. A different signed-in administrator opens **Admin → Accounts → Review Profile Links**. Check the login, member reference and exact numeric sender ID against a message received directly through the provider. A copied name, forwarded message or screenshot is insufficient. Ask the member to identify the NerdHub login they intended to connect.
2. Inspect the entire mapping, including the primary, alternates and Discord ID. If an ID is missing, verify the intended mapping before adding it under **Linked Accounts**. Leave Steam ID empty for a Discord-only member. Refresh the review queue. Resolve any conflicting sign-in claims or mistaken grouping before continuing.
3. Choose **Review**, enter the code from the provider account, confirm the checks and approve. The admin response never includes the expected code. An administrator cannot approve their own link. A single-admin installation needs another trusted reviewer for that administrator's personal links.
4. Use **Reject** to invalidate an unverified request. For a disputed verified link, check **Recent History**, establish ownership independently, then choose **Revoke** and confirm only the mistaken link. Repeat for any other verified provider that still reserves the same group. Refresh and verify the legitimate member's request before approving it. A concurrent or stale approval returns a conflict and cannot overwrite a verified owner.
5. If an administrator changes the group behind a link, NerdHub withholds the changed account details until the group matches again or the link is revoked and verified afresh. Recent History shows the last 20 events per member. The full history in `NH-Games.memberConnections` records actors, actions, account IDs, times and the group for approvals and removals.

## Share handles with members

The audience is **everyone signed in to this installation**, across Discord servers. Use **Edit Profile** to opt in per platform, review **Member Preview**, then save. Both the username and URL are visible when present. Choose a display name suitable for that audience. Members supply these values themselves.

**Find Members** searches shared profiles by display name. Expand a result to copy a handle or open a link. Clearing the field, unchecking sharing or using **Make All Private** and saving withdraws it from subsequent responses. **Make All Private** also covers disabled platforms. If a platform is disabled while you edit it, saving preserves its earlier value and makes it private if you changed the value or unchecked sharing. An untouched disabled field retains its visibility when re-enabled. Previously copied handles cannot be recalled.

`GET /api/profile/members?name=player&page=1` returns up to 25 cards and a `hasMore` flag. Each card contains only `displayName` and the enabled, shared platform values. The directory excludes empty profiles, login claims, email, profile keys, account IDs and verification history. Personal profile and review routes require sign-in, including on trusted-network installations. Browser writes also require a CSRF token.

## Why admin review is required

NerdHub continues to identify the member by [issuer and subject](https://openid.net/specs/openid-connect-core-1_0.html#ClaimStability). Names and email can change. [Authentik scope mappings](https://docs.goauthentik.io/add-secure-apps/providers/property-mappings/#scope-mappings-with-oauth2) can use custom attributes, including values collected through forms. ID-token inclusion depends on provider configuration. The provenance of this installation's custom claims has not been established.

The API treats `steam_id`, `steamId`, `discord_id` and `discordId` solely as suggestions. No Authentik configuration change is required. Earlier claim-based displays require review before appearing as verified links. Following the [principle of checking both accounts](https://auth0.com/docs/manage-users/user-accounts/user-account-linking/link-user-accounts), a signed-in member requests a challenge and another administrator checks the answer's source. This is a human ownership check. Do not approve without confirming the sender.

## Deployment and rollback

- Deploy the matching frontend and API together. Existing profile handles lack a `shared` flag and stay private. No script imports identities. On startup the API creates a sparse unique index on `memberConnections.ownershipKeys`. Pending requests reserve nothing. A verified link reserves all IDs in its reviewed mapping. Ownership and audit changes use a single revision-checked document write.
- Profile edits keep their own revision. Account changes use `connections.revision` from `GET /api/profile` and the current `sessionId` from `GET /api/session`. Sign out and back in if an old session lacks this value. A member write to `POST /api/profile/connections` always targets the signed-in profile. Only administrators can read and act on `/api/profile/connections/review`.
- Before reverting to an older API, pause writers and verify a backup of both NerdHub databases. Older versions can infer links directly from custom claims. Remove untrusted account claims from the old client and expire sessions carrying them before enabling that behavior again. Keep the issuer, subject and role configuration intact.
- An older API may reject the new visibility flags. Run [profile-rollback.js](https://github.com/TheNerdsHub/NerdHub-Docker/blob/main/maintenance/profile-rollback.js) with an authorized `mongosh` connection and `--file`. Review the read-only counts first. For an intentional rollback set `NERDHUB_PROFILE_ROLLBACK=yes` on that invocation only. Run the dry run again and expect zero flags. Each affected profile's revision advances once. Handles, the verification collection and `UserMappings` remain intact. Sharing stays off on a later upgrade until members opt in again.
- The [Docker restore drill](https://github.com/TheNerdsHub/NerdHub-Docker/blob/main/tests/e2e/fixtures/restore.sh) exercises a backup, restore, dry run and two rollback passes against disposable MongoDB databases. From the Docker checkout run `./tests/e2e/run.sh --restore-drill`. Run `./tests/e2e/run.sh api.spec.mjs member-profiles.spec.mjs` to exercise the OIDC fixture, competing claims, admin recovery, ownership, Game Night, Discord matching and member visibility.
