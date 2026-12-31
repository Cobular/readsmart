# Deviations

Where the build differs from the spec, or goes past it. None of the spec's fixed items has changed.

## Can't be built as written

### Moving documents to Shortlist

- **Spec:** `update_documents` moves documents between Reader's locations.
- **What happened:** Readwise's update API accepts only `new`, `later`, `archive` and `feed`. Documents already in Shortlist can be found, filtered and moved out.
- **Options:** leave it out, or use a tag as a stand-in.
- **Chosen:** leave it out. The tool says why instead of failing quietly.

### Webhook secrets

- **Spec:** the settings page has a webhook URL and secret.
- **What happened:** Readwise makes the secret, sends it inside the request body rather than signing the request, and wants the endpoint tested before the webhook, and so the secret, exists.
- **Chosen:** the unguessable address always applies. The secret is checked too, once it's saved. A webhook can only start a sync.

### Telemetry in the embedding library

- **Spec:** what people read stays on the server, with no outside embedding service.
- **What happened:** ONNX Runtime 1.32 sends usage events to Microsoft by default, and version 0.1.0 shipped with that on. Its privacy notes describe trace events and say custom model metadata isn't uploaded. They don't list every field.
- **Chosen:** the image sets `ORT_DISABLE_TELEMETRY=1`, which stops the uploader from being created. The smoke test fails if telemetry comes back. Runs outside the image need the variable set by hand.

## Choices the spec left open

- **Auto-merge:** GitHub's built-in auto-merge for every Dependabot PR, following the pending suggestion in the spec rather than the older text (majors waiting 48 hours, a `hold` label). Close a PR to stop it.
- **Embedding model:** the 8-bit build of bge-small-en-v1.5. It ran about twice as fast as full precision here, and its vectors were nearly identical (cosine 0.993 or higher).
- **HTML parsing:** [AngleSharp](https://github.com/AngleSharp/AngleSharp), which the spec's library list doesn't have. .NET has no HTML parser of its own.
- **Substring matching:** the trigram index covers titles, authors, sites and tags. Body text matches whole words and word beginnings, which keeps the index much smaller.
- **Search page session:** one hour, the same as an access token, so removing someone takes the same time everywhere.

## Added

- `delete_document` needs `confirm: true`.
- `update_documents` can check an expected count, and changes at most 500 documents per call.
- The search page installs on a phone. Its service worker keeps only an offline message, never documents or searches.
- Tools refuse arguments they don't know, so a mistyped filter can't silently widen a change.
- A document's panel shares its original link, and shares or downloads the document as Markdown. That is converted from Readwise's HTML when someone asks, because the index keeps only plain text, so it counts towards Readwise's rate limit. Highlights and notes aren't in it. Reader's own public link shows those, and Readwise's API has no documented way to turn that on.
- Search logging, for the people a deployment names and for anyone who turns on debug mode, which lasts an hour. It records the words, the timing and document IDs, never titles or text. A proxy in front may log addresses, which include the search page's words, so turn that off for requests with a `q`.
- The index loads before the server takes requests, so a restart takes a few seconds longer and the first search doesn't stall.
- Search history on the page, for the last 50 searches. It stays in the browser's local storage, shows only to the account that made it, and goes when they sign out. Searches made through Claude aren't in it.
- An exact-words boost, off until it's measured on a real library.

## Open

- **Thumbnails** load from the publishers' own servers, as in Reader, without saying which page they're on. A publisher can still see that someone fetched its image. Proxying them would avoid that.
- **Readwise's terms** on keeping a full-text copy per person need a check before anyone but the owner joins.
- **Ranking** has only been tuned on made-up documents. The real eval set decides it.
