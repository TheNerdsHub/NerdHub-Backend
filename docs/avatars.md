# Profile pictures with Authentik

**Use a browser-readable HTTPS image URL for the OIDC `picture` claim.** Configure a separate settings page for the **Change Picture** link. The file a user uploads through Authentik and the URL an OIDC client needs are different values.

## What NerdHub does

- [NerdHub’s OIDC handler](../Authentication/Access.cs) receives the `profile` claims in the ID token. [ASP.NET Core](https://learn.microsoft.com/en-us/aspnet/core/security/authentication/claims?view=aspnetcore-10.0) supports this directly. NerdHub does not fetch UserInfo. It keeps the first usable `picture` before issuing the cookie and drops invalid or duplicate pictures. Other claims, including subject, groups and account IDs, remain unchanged.
- Profile images and the optional settings link must be absolute HTTPS URLs of up to 2,048 characters, without embedded credentials. The signed-in browser loads the picture directly without a referrer. An empty, invalid or broken picture falls back to initials. No profile image is copied into MongoDB.
- Set `OIDC_PROFILE_SETTINGS_URL="https://auth.example.org/if/user/#/settings"` in Compose, or `Auth__ProfileSettingsUrl` when running the backend directly. Replace the example with the actual [user settings page](https://docs.goauthentik.io/users-sources/user/account-types/internal-users/#access-user-settings) for this installation. Recreate the app container after an environment change. Leave this blank if members cannot manage their own pictures.
- After saving, **sign out of NerdHub and sign back in**. Refreshing the page reuses the existing session claims. A replacement image should have a new URL or a versioned path to avoid stale browser caches. The settings link opens a new tab.

## Authentik configuration

1. Record the deployed Authentik version, current brand, settings flow, avatar sources and provider scope mappings. Use a test account. Keep the existing settings flow and mappings available for rollback.
2. To support an upload in Authentik, add an optional **File** prompt with field key `attributes.avatar` to a copy of the brand’s [user settings flow](https://docs.goauthentik.io/add-secure-apps/flows-stages/flow/executors/user-settings/). Follow the [Prompt](https://docs.goauthentik.io/add-secure-apps/flows-stages/stages/prompt/) with [User Write](https://docs.goauthentik.io/add-secure-apps/flows-stages/stages/user_write/) configured to update the current user. Select that flow in the [brand](https://docs.goauthentik.io/customize/branding/). In [System settings → Avatars](https://docs.goauthentik.io/sys-mgmt/settings/#avatars), put `attributes.avatar` before the intended fallbacks, for example `attributes.avatar,initials`. Avatar source order is installation-wide, so check another user too.
3. **Check the stored value.** The File prompt stores an inline data URI. Authentik can use it internally. [OIDC calls for a URL pointing at an image](https://openid.net/specs/openid-connect-core-1_0.html#StandardClaims), and Authentik’s [upstream profile mapping](https://github.com/goauthentik/authentik/blob/main/blueprints/system/providers-oauth2.yaml) excludes inline images. Avoid putting file bytes in an ID token or cookie. For a shared picture, use a managed, stable HTTPS source. A URL-valued attribute can supply both Authentik and other clients. For uploads, an approved publishing service must validate the image, host it and keep a separate URL attribute synchronized on replacement and removal. Do not expose a private upload just to make the browser request succeed.
4. Test the existing `profile` mapping first. If an accessible HTTPS URL is already returned as `picture`, keep it. Otherwise, in **Customization → Property Mappings**, copy the provider’s current `profile` scope mapping. Preserve its existing claims and add or replace only `picture`. The following example assumes the existing dictionary is named `claims` and a trusted publishing service writes `attributes.avatar_https`. Replace the example host with the approved image origin.

   ```python
   image = ak_obj_attr(user, "avatar_https", "")
   if isinstance(image, str) and image.startswith("https://media.example.org/avatars/"):
       claims["picture"] = image
   else:
       claims.pop("picture", None)
   return claims
   ```

5. Assign the tested mapping to NerdHub’s OAuth2/OIDC provider in place of the original `profile` mapping. Retain the other scopes. Check **Include claims in id_token**. Authentik’s [scope mapping documentation](https://docs.goauthentik.io/add-secure-apps/providers/property-mappings/#scope-mappings-with-oauth2) explains why a value available only from UserInfo is insufficient. Do not put account identifiers or roles into a user-editable avatar field. Review each additional OIDC client separately before enabling the mapping.

## Verification and limits

The backend tests exercise the requested scope, ID-token path, URL validation, cookie filtering, preservation of groups and account claims, and anonymous sessions. The Docker [avatar fixture](https://github.com/TheNerdsHub/NerdHub-Docker/blob/main/tests/e2e/avatars.spec.mjs) issues fresh ID tokens with initial, replacement, missing, broken, inline and HTTP values. It checks the link, loaded image, initials and a retained admin role at 375 pixels wide.

As of 29 December 2026, the live installation’s version, available settings, actual ID-token claims, upload lifecycle and a second client are unverified. Signed-out requests returned HTTP 403. No live identity-provider or production settings were changed. Verify upload, replacement and removal in both the provider and a second client using a non-admin test account, with a fresh sign-in at each step. Compare only the expected claim names, the image URL’s origin and visible results. Keep raw tokens and private images out of diagnostics.
