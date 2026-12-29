# Readsmart

Search everything you've saved to [Readwise](https://readwise.io) and Reader (Library, Feed and highlights) by keyword and by meaning. Claude uses it as an MCP server called **Readwise Search MCP**, and people get a search page that looks like Reader. Both use the same search, so they see the same ranking.

It's built for a few people sharing one server. Sign-in is [authentik](https://goauthentik.io)'s job: Readsmart has no accounts, no token endpoint and no API keys of its own.

## Use it

1. Open the server's address, sign in, and save your [Readwise access token](https://readwise.io/access_token) on the settings page. Your library starts importing.
2. In Claude, add `https://<your host>/mcp` as a connector and sign in. For Claude Code:

   ```bash
   claude mcp add --transport http readwise-search-mcp https://<your host>/mcp
   ```

3. On a phone, add the search page to your home screen: **Share → Add to Home Screen** in Safari on iOS, or **⋮ → Add to Home screen** in Chrome on Android. It opens like an app, and it needs a connection to search.

| Tool | What it does |
| --- | --- |
| `search` | Finds documents by keyword, meaning or both, with filters |
| `get_document` | Reads a document's text, highlights and notes |
| `browse` | Lists documents by location, tag, date and so on |
| `find_similar` | Finds documents like one you name |
| `index_status` | Shows how fresh the index is, and embedding progress |
| `update_documents` | Moves, tags or marks documents, with a dry run first |
| `save` | Saves a URL to Reader |
| `delete_document` | Deletes one document, once confirmed |

## How it works

One ASP.NET Core process and one SQLite file. A sync loop copies each person's library from Readwise every five minutes, and webhooks can bring that forward. Text goes into two FTS5 indexes. A small embedding model ([bge-small-en-v1.5](https://huggingface.co/BAAI/bge-small-en-v1.5)) runs in the same process on the CPU, so no document or query goes to an outside search or embedding service. Results from both are merged by rank.

Every request to `/mcp` needs an authentik token with the right signature, issuer, audience, scope and group. Readwise tokens are encrypted in the database. Logs never hold document text or titles. They hold a person's searches only if the deployment names that person in `search.alwaysLog`, or for an hour after they turn on debug mode in settings. The search page keeps your last 50 searches in your browser, not on the server, until you clear them or sign out.

## Deploy it

The chart is at `oci://ghcr.io/cobular/charts/readsmart`, and [values.yaml](charts/readsmart/values.yaml) explains each setting. You need:

- **A Secret** with `Readsmart__TokenKey` and `Readsmart__Web__ClientSecret`.
- **An authentik login for the page:** a confidential OAuth2 provider with the redirect URI `https://<your host>/signin-oidc` and the `openid` and `profile` scopes.
- **Authentik entries for Claude:** two public OAuth2 providers whose client IDs are the addresses Anthropic publishes. Both need the global issuer mode and a `readsmart` scope mapping that adds a `groups` claim.

  | | Client ID | Redirect URI |
  | --- | --- | --- |
  | Claude | `https://claude.ai/oauth/mcp-oauth-client-metadata` | `https://claude.ai/api/mcp/auth_callback` |
  | Claude Code | `https://claude.ai/oauth/claude-code-client-metadata` | regex: `http://(localhost\|127\.0\.0\.1):[0-9]{1,5}/callback` |

- **A discovery route:** send `/.well-known/oauth-authorization-server` on authentik's host to Readsmart. Authentik accepts those client IDs but [doesn't advertise it yet](https://github.com/goauthentik/authentik/issues/27431), and Claude checks that file first.

Run one replica: SQLite has a single writer. Back up the volume, because it holds everyone's (encrypted) Readwise tokens.

## Work on it

You need the .NET 10 SDK.

```bash
scripts/fetch-model.sh                         # the embedding model, about 35 MB
dotnet test
dotnet run --project tools/Readsmart.DevHost   # http://localhost:5080
```

The dev host runs the real app against a stand-in authentik and Readwise with a made-up library. Its Readwise token is `demo`.

To judge a ranking change, score it against real questions. They describe what someone reads, so keep them out of this repo. `eval/` is ignored by git.

```bash
kubectl exec -i -n readsmart deploy/readsmart -- dotnet Readsmart.dll eval < eval/questions.json
```

Add `--exact 2` to compare the current ranking with an exact-words boost of 2, and `--sample 200` to also try hundreds of searches made up from the library itself. A change should find more without losing what already worked, and take no longer.

```json
[{ "ask": "that essay about lighthouses", "expect": ["part of its title"], "vague": true, "top": 3 }]
```

Every merge to `main` that changes the app releases a new image and chart with the same version. `feat:` raises the minor version, `!` marks a breaking change, and anything else is a patch. Where the build differs from its design, [DEVIATIONS.md](DEVIATIONS.md) says why.

MIT licensed.
