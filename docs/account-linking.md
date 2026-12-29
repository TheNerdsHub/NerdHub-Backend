# Linking Steam and Discord accounts

One signed-in administrator can link an existing mapping to any listed member, including themselves. A request from the member is optional. Links are private and do not grant sign-in or administrator access. Publishing a profile handle and enabling Discord messages are separate member choices.

## Link an account for someone

1. Open **Admin → Accounts**. Use **Add Linked Account** if the primary mapping is missing. Leave Steam blank for a Discord-only member. For each additional Steam account, create its own row without Discord, choose **Link as Alt**, then choose its primary. A Steam-only primary works. Keep Discord on the primary if the player uses it.
2. Choose **Link Profile** beside any row, including an alt. Alternatively use **Link Profiles** and search for a username, nickname or ID. Each Steam group has one entry. Check the primary, all alts and the Discord number shown under the selectors.
3. Select **Sign-in Profile**. Your own entry says **(you)**. Check the login even if NerdHub suggests a person. Select Steam, Discord or both. A provider can be added later. A request for an alt in this group can be approved with the rest of the group.
4. Choose **Review Links** or **Add Another** to prepare more pairs. **Review Suggestions** previews unambiguous name matches. Check, edit or remove each pair before **Save Links**. Up to 100 different people and account groups fit in one batch. To link a separate Steam-only and Discord-only row to the same person, save one first and reopen the other.
5. Have the member check **Profile → Linked Accounts**. A user linked before their first sign-in sees the same links on first login. Steam shows the primary and all its alts. **Add Game** offers the primary as the owner. Discord makes **Wishlists → Price Alerts → Send Discord DMs** available when delivery is configured. Members must opt in themselves.

See the [illustrated administrator guide](https://github.com/TheNerdsHub/NerdHub-Docker/wiki/Link-member-accounts) and [member guide](https://github.com/TheNerdsHub/NerdHub-Docker/wiki/Link-Steam-or-Discord).

## Choose the list of members

**Local sign-ins.** With the three directory settings blank, NerdHub remembers the member key, issuer, login and optional name on sign-in in `NH-Games.memberLogins`. The list includes the current administrator and people recorded since the update for the current issuer. An existing session may need to sign out and back in. This historical list cannot check current group membership. Saving a login is best effort during a database outage.

**Authentik.** To link members before they visit NerdHub, configure a dedicated read-only [service account API token](https://docs.goauthentik.io/users-sources/user/account-types/service-accounts/#create-an-api-token) with [permission to view the intended users](https://docs.goauthentik.io/users-sources/access-control/permissions). Use the member group's UUID. On Authentik 2026.11.1 a service account role with the `authentik_core.view_user` object permission on each intended user was sufficient. For a role scoped to individual users, extend that permission when new people join. Select **API Token** for the token intent. The app password created with a service account serves a different purpose. Keep the administrator group and the OIDC client secret separate. Do not change the provider's existing subject mode to set up this feature.

| Docker deployment setting | Standalone API setting | Value |
| --- | --- | --- |
| `AUTHENTIK_DIRECTORY_TOKEN` | `Authentik__Token` | Service account API token, available only to the app |
| `AUTHENTIK_MEMBER_GROUP_ID` | `Authentik__GroupId` | UUID of the group whose direct members should appear |
| `AUTHENTIK_SUBJECT_MODE` | `Authentik__SubjectMode` | Match the NerdHub provider. Blank uses `hashed_user_id` |

NerdHub queries [Authentik's users endpoint](https://api.goauthentik.io/reference/core-users-list/) on the HTTPS origin of `Auth__Authority` on open, refresh and save. It pages through active internal and external users using [groups_by_pk](https://github.com/goauthentik/authentik/blob/version/2026.11.1/authentik/core/api/users.py#L538-L553) and checks each user's direct group IDs. Service accounts, inactive users and indirect-only members are excluded. The signed-in administrator is always available. An invalid configuration, incomplete list or failed lookup shows a warning and leaves only the current administrator available. Removing someone from a group does not revoke previously saved links. Review those separately.

The [OIDC issuer and subject](https://openid.net/specs/openid-connect-core-1_0.html#ClaimStability) identify the same profile before and after first sign-in. Match Authentik's [subject mode](https://github.com/goauthentik/authentik/blob/version/2026.11.1/authentik/providers/oauth2/id_token.py#L133-L147) exactly. `hashed_user_id` uses Authentik's `uid` as supplied, `user_id` uses decimal `pk`, and `user_uuid` uses the canonical UUID. For other modes leave all three settings blank. Misconfigured modes can produce links for a different profile. Check one known member before linking a batch.

## Requests, corrections and recovery

- Members can optionally choose **Connect Steam** or **Connect Discord** in **Profile → Linked Accounts**, check the number, then choose **Request Steam Link** or **Request Discord Link**. A Steam ID has 17 digits. Members can cancel pending requests and use **Refresh Links** after approval.
- One administrator can open **Review Profile Links**, choose **Review Steam** or **Review Discord**, check the person and group, tick the confirmation and choose **Approve Link**. Self-approval is allowed. **Reject Request** closes an incorrect request. Existing pending requests remain reviewable. Obsolete code and expiry fields are ignored and dropped on the next write to that record.
- A link reserves the entire reviewed group for that member, including all Steam alts. Only the selected providers become usable. If the group changes, affected links pause. After adding or removing an alt, choose **Check Profile Links** to reopen the primary. You can also use **Link Profile** on the updated row. Reconfirm the affected providers together. If the old ID left the group or the wrong person was linked, use **Review Profile Links → Recent History**, then revoke each incorrect link that still reserves the account. Link the intended person after checking the corrected mapping.
- Members may use **Disconnect Steam** or **Disconnect Discord** and **Confirm Disconnect**. Other links remain active. Disconnecting or revoking Discord stops pending messages. Reconnecting or reconfirming a changed Discord link requires fresh DM consent. Website alerts, targets, game ownership, Steam sync, Game Night, quote bylines, roles and shared handles stay in place. Messages already handed to Discord may still arrive.

## Share handles with members

The audience is **everyone signed in to this installation**, across Discord servers. Use **Edit Profile** to opt in per platform, review **Member Preview**, then save. Both the username and URL are visible when present. Choose a display name suitable for that audience. Members supply these values themselves.

**Find Members** searches shared profiles by display name. Expand a result to copy a handle or open a link. Clearing the field, unchecking sharing or using **Make All Private** and saving withdraws it from subsequent responses. **Make All Private** also covers disabled platforms. If a platform is disabled while you edit it, saving preserves its earlier value and makes it private if you changed the value or unchecked sharing. An untouched disabled field retains its visibility when re-enabled. Previously copied handles cannot be recalled.

`GET /api/profile/members?name=player&page=1` returns up to 25 cards and a `hasMore` flag. Each card contains only `displayName` and the enabled, shared platform values. The directory excludes empty profiles, login claims, email, profile keys, account IDs and verification history. Personal profile and review routes require sign-in, including on trusted-network installations. Browser writes also require a CSRF token.

## Directory and assignment API

A signed-in administrator calls `GET /api/profile/connections/directory` for the current source, warnings, members and account groups. The response omits raw subjects, email fields, user attributes and credentials. The login itself can be an email address if configured that way. Name comparisons ignore case and surrounding spaces. Ambiguity on either side, even via an alt's nickname, suppresses the suggestion. Steam and Discord claims only suggest account numbers.

Send `POST /api/profile/connections/assign` with the current `sessionId`, directory `source`, `confirmed: true` and an `assignments` array. Each item carries the selected `memberId`, `login`, `revision`, mapping `username`, complete ordered `group` from the directory and `providers` chosen from `steam` and `discord`. Include the session cookie and `X-CSRF-TOKEN` header.

The API rechecks the roster, mappings, pending links, ownership and revisions before the first write. A stale preview returns 409. A race during writes can return a mix of `assigned` and `conflicts` in a successful response. Each member's selected providers commit together. Review only the failed rows again. **Recent History** shows the newest 20 actions per member. The full record preserves actors, account IDs, timestamps and the reviewed groups.

## Deployment and rollback

- Deploy the matching frontend and API together. Existing profile handles lack a `shared` flag and stay private. Opening the Authentik list writes no assignments. On startup the API creates a sparse unique index on `memberConnections.ownershipKeys`. Pending requests reserve nothing. A verified link reserves all IDs in its reviewed mapping. Ownership and audit changes use a single revision-checked document write.
- Profile edits keep their own revision. Account changes use `connections.revision` from `GET /api/profile` and the current `sessionId` from `GET /api/session`. Sign out and back in if an old session lacks this value. A member write to `POST /api/profile/connections` always targets the signed-in profile. Only signed-in administrators can use the `review`, `directory` and `assign` routes under `/api/profile/connections`.
- Before reverting to an older API, pause writers and verify a backup of both NerdHub databases. Older versions can infer links directly from custom claims. Remove untrusted account claims from the old client and expire sessions carrying them before enabling that behavior again. Keep the issuer, subject and role configuration intact.
- An older API may reject the new visibility flags. Run [profile-rollback.js](https://github.com/TheNerdsHub/NerdHub-Docker/blob/main/maintenance/profile-rollback.js) with an authorized `mongosh` connection and `--file`. Review the read-only counts first. For an intentional rollback set `NERDHUB_PROFILE_ROLLBACK=yes` on that invocation only. Run the dry run again and expect zero flags. Each affected profile's revision advances once. Handles, the verification collection and `UserMappings` remain intact. Sharing stays off on a later upgrade until members opt in again.
- The [Docker restore drill](https://github.com/TheNerdsHub/NerdHub-Docker/blob/main/tests/e2e/fixtures/restore.sh) exercises a backup, restore, dry run and two rollback passes against disposable MongoDB databases. From the Docker checkout run `./tests/e2e/run.sh --restore-drill`. Run `./tests/e2e/run.sh api.spec.mjs member-profiles.spec.mjs profile-assignments.spec.mjs` to exercise the OIDC fixture, competing claims, admin recovery, ownership, Game Night, Discord matching and member visibility.
