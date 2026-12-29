# Daily Discord posters

The existing `/quote-of-the-day` command sends a readable embed. With [Attach Files](https://docs.discord.com/developers/topics/permissions#permissions-bitwise-permission-flags) in that channel, it also tries to attach a locally rendered 1280 × 800 JPEG. The [interaction’s app permissions](https://docs.discord.com/developers/interactions/receiving-and-responding#interaction-object) determine whether the bot requests it. No extra credentials, scheduled posts or external rendering service are involved. Test the command in one channel with Attach Files and one without. Both should get a single reply.

## Phone previews

These fictional examples were rendered by [DailyPoster](../Services/DailyPoster.cs) and reduced to 320 × 200. The full text, speaker, submitter and date still appear in the Discord embed.

| Example | Preview | Observation |
| --- | --- | --- |
| Short | ![One more round, by Zoë](posters/short-phone.jpg) | Keeping one line leaves the horizon visible. |
| Longer | ![A joke about a shortcut, by Renée](posters/long-phone.jpg) | Six balanced lines remain readable against the pale mist. |
| Conversation | ![Alex asks whether Jo saved the game. Jo saved the screenshot.](posters/dialogue-phone.jpg) | Each speaker stays on a separate line, including the original dialogue labels. |

The minimum body and credit sizes correspond to 14 and 12 pixels at this width. Under the text, the overlay darkens a white background to about `#63656a` or darker, giving white type about 5.8 to 1 contrast before JPEG compression. The bundled fonts handle Latin accents, Cyrillic and some simple monochrome emoji. Joined emoji, unsupported glyphs, scripts requiring complex shaping, long unbreakable words and text that cannot fit get the text embed alone. A local smoke test rendered these three examples in 25–83 ms each, including the first font load. This is an observation on one machine.

## Delivery and privacy

1. The bot gets its server’s current pick from `GET /api/Quotes/daily?guildId=…`. The server includes `X-NerdHub-Poster` on suitable bot responses. The version covers the guild, quote ID, text and resolved speakers.
2. The bot echoes that header to `GET /api/Quotes/daily/poster?guildId=…` with its usual internal bearer credential. This endpoint requires the bot credential even in trusted-network mode. It checks the active rotation and current bylines before accessing a versioned, 30-minute in-memory cache. Response caching is disabled. If the quote changed (409) or disappeared (404), the bot refreshes the text once. Previously sent Discord replies do not change.
3. An unsuitable layout, busy renderer or rendering failure returns 204. A 1.5-second poster timeout or missing permission leaves the text embed intact. If Discord rejects the file, the bot edits the same deferred reply without the attachment. The normal empty-archive response still applies.

Run `dotnet test Tests/NerdHub.Tests.csproj --filter FullyQualifiedName~Daily` here and `npm test` in NerdHub-Discord. The Docker fixtures exercise both local application instances, rendering, stale versions, archival, deletion and the bot command against MongoDB. These tests use simulated Discord interactions.

## Options considered on 29 December 2026

| Option | Tradeoffs |
| --- | --- |
| **Bundled photographs and SkiaSharp** | Selected. The bot and NerdHub already handle the quote. No third party receives it for rendering. Fixed assets provide predictable availability, cost and layout. |
| [Pixabay API](https://pixabay.com/api/docs/) | Suitable for a future human-curated search using fixed themes, `image_type=photo`, `orientation=horizontal` and `safesearch=true`. Show the source with search results, cache queries for 24 hours, respect the response rate limits and download selected images locally. The API discourages automated traffic and forbids systematic collection and permanent image hotlinks. The [content license](https://pixabay.com/service/license-summary/) restricts standalone redistribution. Keep raw Pixabay images out of this repository and confirm the proposed automation with Pixabay before enabling unattended searches. |
| [Bannerbear](https://developers.bannerbear.com/v2/) | Templates accept photos and text, transmitting names and quotes to the service. Asynchronous rendering typically takes seconds and requires a webhook or polling. Synchronous requests time out at ten seconds. [Automate](https://www.bannerbear.com/pricing/) lists 1,000 monthly API credits for US$49. A single normal-scale JPEG costs one credit. [Renders are retained during a subscription](https://www.bannerbear.com/blog/bannerbear-vs-creatomate/). Zero data retention is listed on Enterprise. |
| [Cloudinary](https://cloudinary.com/documentation/layers) | [Width-based text wrapping](https://cloudinary.com/documentation/image_text_layer_advanced_options) works with `c_fit`. A height cap can truncate text. Text can appear in transformation URLs and logs. [Authenticated delivery](https://cloudinary.com/documentation/control_access_to_media) protects derivatives but signed links can be shared. The [free plan](https://cloudinary.com/pricing) lists 25 credits per month across storage, delivery and processing. |

## Bundled resources

The following U.S. National Park Service photographs are identified as public domain in the United States on their source records. The [bundled files](../Services/Posters/) use the 1280-pixel Wikimedia Commons versions. SkiaSharp crops them when rendering. No endorsement is implied.

- [Lodgepole pine forest in the fog](https://commons.wikimedia.org/wiki/File:Lodgepole_pine_forest_in_the_fog_%2853117735527%29.jpg) by Jacob W. Frank, Yellowstone National Park.
- [Rialto Beach sunset](https://commons.wikimedia.org/wiki/File:Sunset_rialto_beach_scenic_NPS_Photo_%2816691235584%29.jpg) by M. Garland, Olympic National Park.
- [Grand Teton National Park at sunrise](https://commons.wikimedia.org/wiki/File:Grand_Teton_National_Park_%2833106145651%29.jpg) by David Restivo.
- DejaVu Serif Bold and DejaVu Sans are embedded with their [license and copyright notices](../Services/Posters/DejaVu-LICENSE.txt).
