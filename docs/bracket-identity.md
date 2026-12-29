# Moving saved bracket picks to verified accounts

Before upgrading an installation that has used sign-in, check for older picks. Stop all old app writers before allowing the new app to accept picks, even when the inventory is empty. Overlapping versions can write separate sheets for the same person. Repeat the inventory after stopping the old writers. No migration is needed on a fresh installation or when the final inventory finds zero legacy sheets.

## What members see

**My Picks** uses the same sign-in provider and account identifier as **My Profile**. Two providers can assign the same identifier to different people. Older predictions recorded only the identifier.

While a bracket has any unverified sheets, **My Picks** is paused for everyone signed in on that bracket. The master, results, correction history and standings remain available. Earlier predictions still count after the deadline. Those entries have no **(you)** marker until verified. Ask an administrator to check the upgrade, then select **Refresh** on the board. Other brackets still work. Installations without sign-in still use the existing **NerdHub.Picks** browser cookie.

## Check before upgrading

1. Find `maintenance/bracket-identity.js` in the matching [NerdHub-Docker checkout](https://github.com/TheNerdsHub/NerdHub-Docker). Use an authorized `mongosh` connection to the intended deployment. The examples assume a shell with access to the script, a reachable private database host and a username that authenticates against `admin`. Supply the password at the prompt. In Compose, keep MongoDB private and run the shell inside its network.
2. Run the read-only inventory with both migration variables unset. It reports a count without printing subjects or predictions.

   ```sh
   mongosh --host "$mongo_host" --username "$mongo_user" --authenticationDatabase admin \
     --file maintenance/bracket-identity.js
   ```

   For the supplied Compose stack, leave the database running. From the Docker checkout, set `mongo_user` to your existing MongoDB administrator username and use the following read-only inventory. It mounts just the script and connects to the existing database over the private network. Enter the password when prompted.

   ```sh
   docker compose run --rm --no-deps \
     -v "$PWD/maintenance/bracket-identity.js:/maintenance/bracket-identity.js:ro" \
     --entrypoint mongosh mongo --host mongo --username "${mongo_user:?Set the administrator username}" \
     --authenticationDatabase admin --file /maintenance/bracket-identity.js
   ```

3. If any legacy sheets exist, establish that **one verified issuer covered every legacy sheet**. Check sign-in provider records and deployment history for the entire period. [MemberKey.For](../Services/MemberKey.cs) takes the exact `iss` claim, falling back to the session's configured `Auth:Authority` when the claim is absent. Match the historical value exactly, including case and trailing slash. Today's authority, a matching username or the first person to sign in cannot prove ownership.
4. **If ownership is uncertain or the old data spans providers, leave the rows untouched.** The new app can serve the historical boards with My Picks paused. Start a fresh bracket for new submissions if needed. Never assign the entire collection to one of several possible providers.

## Move the sheets

Schedule this work before a pick deadline. Pause access to the app and stop every writer, including any older app instances. Verify a restorable backup of both NerdHub databases and record the total sheet count in `NH-Games.bracketPicks`. Preserve the original provider and its subject configuration during this upgrade.

Set the shell variable `verified_issuer` to the independently confirmed historical HTTPS issuer. Run the preflight. It checks destination keys without changing the database.

```sh
NERDHUB_BRACKET_LEGACY_ISSUER="${verified_issuer:?Verify the historical issuer first}" \
  mongosh --host "$mongo_host" --username "$mongo_user" --authenticationDatabase admin \
  --file maintenance/bracket-identity.js
```

Review the counts against the inventory. If they agree, apply once with the same issuer. These variables belong only to this command. Keep them out of the deployed app's environment.

```sh
NERDHUB_BRACKET_LEGACY_ISSUER="${verified_issuer:?Verify the historical issuer first}" \
  NERDHUB_BRACKET_APPLY=yes \
  mongosh --host "$mongo_host" --username "$mongo_user" --authenticationDatabase admin \
  --file maintenance/bracket-identity.js
```

For the Compose command above, add `-e NERDHUB_BRACKET_LEGACY_ISSUER="${verified_issuer:?Verify the historical issuer first}"` before `--entrypoint` for the dry run. Only after reviewing the counts, add `-e NERDHUB_BRACKET_APPLY=yes` alongside the issuer for the conversion. Omit both options for the final inventory.

The script changes `<bracket>:user:<subject>` to `<bracket>:member:<profile key>`. It checks every destination before writing, copies and verifies each complete sheet, then removes its old key. Picks, revisions, display names, existing member sheets and browser cookies are preserved. A conflicting destination stops the run. The app never migrates rows at login.

## Verify, recover or roll back

- Repeat the read-only inventory. Expect zero legacy sheets and the same total number of sheets as before the migration. Deploy the matching frontend and API together. Before reopening access, verify a known participant's selections and **(you)** marker, confirm another account sees only its own picks and compare standings with the original scores.
- If interrupted, keep the app offline. A copy and its source can coexist temporarily. Recheck the preflight using the **same verified issuer**. An identical copy can be resumed safely. A different destination requires manual review. Do not overwrite either sheet or reopen traffic with duplicate rows.
- To roll back before reopening, restore the verified pre-upgrade backup together with the earlier app and original sign-in configuration. If writes have resumed, preserve the new data and reconcile changes on a separate restore first. The old app cannot identify issuer-scoped sheets and may create duplicate entries. Before a later provider change, invalidate old sessions and verify the new provider's account mappings separately.
- From the Docker checkout, `./tests/e2e/run.sh --restore-drill` exercises the maintenance script on disposable data. `./tests/e2e/run.sh bracket-identity.spec.mjs` checks the member view before and after verification.
