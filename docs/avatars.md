# Profile pictures with Authentik

**Use a browser-readable HTTPS image URL for the OIDC `picture` claim.** Configure a separate settings page for the **Change Picture** link. The file a user uploads through Authentik and the URL an OIDC client needs are different values.

## What NerdHub does

- [NerdHub’s OIDC handler](../Authentication/Access.cs) receives the `profile` claims in the ID token. [ASP.NET Core](https://learn.microsoft.com/en-us/aspnet/core/security/authentication/claims?view=aspnetcore-10.0) supports this directly. NerdHub does not fetch UserInfo. It keeps the first usable `picture` before issuing the cookie and drops invalid or duplicate pictures. Other claims, including subject, groups and account IDs, remain unchanged.
- Profile images and the optional settings link must be absolute HTTPS URLs of up to 2,048 characters, without embedded credentials. The signed-in browser loads the picture directly without a referrer. An empty, invalid or broken picture falls back to initials. No profile image is copied into MongoDB.
- Set `OIDC_PROFILE_SETTINGS_URL="https://auth.example.org/if/user/#/settings"` in Compose, or `Auth__ProfileSettingsUrl` when running the backend directly. Replace the example with the actual [user settings page](https://docs.goauthentik.io/users-sources/user/account-types/internal-users/#access-user-settings) for this installation. Recreate the app container after an environment change. Leave this blank if members cannot manage their own pictures.
- After saving, **sign out of NerdHub and sign back in**. Refreshing the page reuses the existing session claims. A replacement image should have a new URL or a versioned path to avoid stale browser caches. The settings link opens a new tab.

## Authentik configuration

1. Record the deployed Authentik version, current brand, settings flow, avatar sources and provider scope mappings. Use a test account. Keep the existing settings flow and mappings available for rollback.
2. For a shared picture, prefer a trusted service writing an approved HTTPS URL to `attributes.avatar`. In [System settings → Avatars](https://docs.goauthentik.io/sys-mgmt/settings/#avatars), place that attribute before the intended fallbacks, for example `attributes.avatar,initials`. Avatar source order is installation-wide, so check another user too. With a working URL, Authentik’s [2026.11.1 profile mapping](https://github.com/goauthentik/authentik/blob/version/2026.11.1/blueprints/system/providers-oauth2.yaml) can already emit the [OIDC picture claim](https://openid.net/specs/openid-connect-core-1_0.html#StandardClaims).
3. To test an Authentik upload, copy the [user settings flow](https://docs.goauthentik.io/add-secure-apps/flows-stages/flow/executors/user-settings/) on a test [brand](https://docs.goauthentik.io/customize/branding/). Use a dedicated picture-change form with a required [File prompt](https://docs.goauthentik.io/add-secure-apps/flows-stages/stages/prompt/) keyed to `attributes.avatar`, followed by [User Write](https://docs.goauthentik.io/add-secure-apps/flows-stages/stages/user_write/) updating only the current member. Keep it separate from ordinary profile edits. The field holds an inline data URI and accepts arbitrary files. Before saving, reject empty files and validate size, decoded format, still-image content and dimensions on the server. For sharing, an approved publisher must host a browser-readable image and synchronize a URL attribute on replacement and removal. Keep private files private. Provide a separate explicit removal action that clears both attributes. An untouched file input can overwrite a saved upload.
4. Test the existing `profile` mapping first. If an accessible HTTPS URL is already returned as `picture`, keep it. Otherwise, in **Customization → Property Mappings**, copy the provider’s current `profile` scope mapping. Preserve its existing claims and add or replace only `picture`. For the 2026.11.1 default, change `return delete_none_values({` to `claims = delete_none_values({`, leave the existing dictionary in place and append the following. This example expects a trusted publisher to write `attributes.avatar_https`. Adapt the host and filename pattern to that publisher.

   ```python
   image = ak_obj_attr(user, "avatar_https", "")
   if isinstance(image, str) and regex_match(image, r"\Ahttps://media\.example\.org/avatars/[A-Za-z0-9_-]{1,128}\.(?:jpg|jpeg|png|webp)\Z"):
       claims["picture"] = image
   else:
       claims.pop("picture", None)
   return claims
   ```

5. Assign the tested mapping to NerdHub’s OAuth2/OIDC provider in place of the original `profile` mapping. Retain the other scopes. Check **Include claims in id_token**. Authentik’s [scope mapping documentation](https://docs.goauthentik.io/add-secure-apps/providers/property-mappings/#scope-mappings-with-oauth2) explains why a value available only from UserInfo is insufficient. Do not put account identifiers or roles into a user-editable avatar field. Review each additional OIDC client separately before enabling the mapping.

## Isolated provider check

On 29 December 2026, a local fixture exercised selected methods from [Authentik 2026.11.1](https://github.com/goauthentik/authentik/releases/tag/version/2026.11.1) with the release’s Django 5.2.20 and REST framework 3.18.3. It used in-memory SQLite, synthetic members, two client configurations and unsigned claim dictionaries. This tested the source functions without running an Authentik server.

| Check | Observed result |
| --- | --- |
| [Prompt field](https://github.com/goauthentik/authentik/blob/version/2026.11.1/authentik/stages/prompt/models.py), [User Write](https://github.com/goauthentik/authentik/blob/version/2026.11.1/authentik/stages/user_write/stage.py) and [avatar source](https://github.com/goauthentik/authentik/blob/version/2026.11.1/authentik/lib/avatars.py) | Upload and replacement changed the member’s inline avatar. The other member kept initials. A plain-text data URI also passed the File field. |
| [User settings](https://github.com/goauthentik/authentik/blob/version/2026.11.1/web/src/user/user-settings/details/stages/prompt/PromptStage.ts) and [form submission](https://github.com/goauthentik/authentik/blob/version/2026.11.1/web/src/flow/stages/base.ts) | In Chromium and WebKit, the same FormData and FileReader calls returned `data:application/octet-stream;base64,` for an untouched file input, even with a prefilled value. The field accepted that empty file. Separately, omitting the field with an empty default cleared the attribute. An explicit empty string raised a validation error. |
| [Scope evaluation](https://github.com/goauthentik/authentik/blob/version/2026.11.1/authentik/providers/oauth2/views/userinfo.py) and [ID token construction](https://github.com/goauthentik/authentik/blob/version/2026.11.1/authentik/providers/oauth2/id_token.py) | The stock mapping skipped inline avatars and initials. Both clients received a URL-valued avatar. The custom mapping applied only to the client assigned to it. With both configured, replacement appeared on fresh evaluation and removal omitted `picture`. Existing claim sets kept their old URL. Group, subject and synthetic account claims survived. Turning off ID-token claim inclusion omitted the mapped claims. |

## NerdHub verification and live limits

The backend tests exercise the requested scope, ID-token path, URL validation, cookie filtering, preservation of groups and account claims, and anonymous sessions. The Docker [avatar fixture](https://github.com/TheNerdsHub/NerdHub-Docker/blob/main/tests/e2e/avatars.spec.mjs) issues fresh ID tokens with initial, replacement, missing, broken, inline and HTTP values. It checks the link, loaded image, initials and a retained admin role at 375 pixels wide.

As of 29 December 2026, the live installation’s version, available settings, actual ID-token claims, upload lifecycle and a second client are unverified. NerdHub’s public catalog was available on retry. The signed-out session does not provide access to these identity-provider settings. No live identity-provider or production settings were changed. Verify upload, replacement and removal in both the provider and a second client using a non-admin test account, with a fresh sign-in at each step. Compare only the expected claim names, the image URL’s origin and visible results. Keep raw tokens and private images out of diagnostics.
