---
title: Petrio
description: Run the static blog's ASP.NET Core companion for public comments, likes and social sign-in.
---

## What Petrio does

Petrio adds comments, likes and social sign-in to the static blog. The name refers to
a petri dish for conversations. The service's root URL serves its landing page.
This deployment serves maho.dev only. There is no site-owner registration; one or more
configured admins moderate from the [dashboard](#moderation-dashboard) at `/admin`, and
the command line remains available for recovery. Reader sign-in is separate and remains
available when providers are configured.

Signed-in readers can also open a public HTTPS URL from the landing page. Petrio
reuses a supported public ActivityPub object's canonical ID when one is advertised;
otherwise it publishes a new public Note about the page as `@global` on Petrio's
domain. Created discussions are public and subject to the same moderation settings.
Remote fetches reject private addresses, redirects are bounded, and discovery
failures do not create a replacement Note.

For an existing remote ActivityPub root, the standalone discussion shows its
original content and comments known to Petrio. Petrio does not import historical
remote replies, and other servers may not deliver new replies to Petrio. The
original post remains the source of the wider conversation.

RingTail Gen still builds and publishes the articles. Petrio runs separately as an
ASP.NET Core (.NET 10) service and stores discussion data in SQLite. The blog embeds
its comment box only when `serviceUrl` is set in
[discussion-config.json](../static/discussion-config.json). Sharing, copying the article
link, and advanced Fediverse participation work without Petrio. The default configuration
does not point visitors at a nonexistent service.

| Area | Implementation |
|------|----------------|
| Web API | ASP.NET Core minimal APIs with problem details and OpenAPI in development |
| Storage | SQLite through `Microsoft.Data.Sqlite` and Dapper |
| GitHub and Mastodon sign-in | OAuth authorization code with PKCE |
| LinkedIn sign-in | OpenID Connect; the ID token is validated with `Microsoft.IdentityModel` |
| Bluesky sign-in | [idunno.Bluesky](https://bluesky.idunno.dev/) OAuth client (DPoP, PAR, PKCE) |
| ActivityPub | Built in: RSA HTTP signatures, WebFinger, inbox verification, durable delivery queue |
| Browser UI | Static HTML, CSS and JavaScript in `src/Petrio/wwwroot` |

No BadgeFed source is copied. Its separation of external sign-in from local social
identity, and its hand-rolled ActivityPub signing, are the reference model.

## Local setup

Requires the .NET 10 SDK, or a newer SDK with the .NET 10 targeting pack, and the
ASP.NET Core 10 runtime. You also need an existing RingTail Gen build. Build the blog
through its normal publishing workflow, or run the generator into a separate preview
directory. The output must include `discussion-posts.json`.

Run these commands from this directory:

```bash
dotnet test Petrio.slnx
dotnet run --project src/Petrio
```

Configuration lives in the `Petrio` section of
[appsettings.json](src/Petrio/appsettings.json). Override values with environment
variables such as `Petrio__PostManifest`. Relative paths resolve from the project
directory. `PostManifest` may also be an HTTPS URL on the blog origin; Petrio then
reloads it every hour, so new articles get discussions without redeploying Petrio.
Each manifest entry needs `id`, `url` and `title`; the optional `summary`, `cover`
(HTTPS image) and `tags` (`name` plus a tag page `url` on the blog origin) enrich the
Fediverse post. The local database defaults to `app_data/petrio.sqlite`; keep it on
local disk.

Check <http://127.0.0.1:8787/health>. Open
`http://127.0.0.1:8787/embed?post=ARTICLE_ID`, replacing `ARTICLE_ID` with an `id`
from the manifest, to test the actual comment box. The OpenAPI document is at
`/openapi/v1.json` in development, and [Petrio.http](src/Petrio/Petrio.http) has sample
requests. There is no development login bypass. Real provider sign-in still requires
provider configuration and user consent.

> [!TIP]
> Building or testing directly on a `\\wsl.localhost` share from Windows is slow and
> can time out the test host. Run the commands inside WSL, or copy the folder to a
> local disk first.

For an embedded preview, set `serviceUrl` to Petrio's origin in your local preview
output's copy of `discussion-config.json`, not in a production build. The iframe's
allowed parent is `Petrio:BlogOrigin`; for a fully local embedded preview, build with a
local blog base URL and use that same origin. HTTP is accepted only on loopback.

## Sign-in providers

Only configured providers are enabled. Missing credentials produce disabled buttons,
not mock logins. No provider password or app password is collected.

| Provider | Required setup | Callback |
|----------|----------------|----------|
| GitHub | OAuth app; set `Petrio:GitHub:ClientId` and `ClientSecret`; `read:user` scope | `/auth/github/callback` |
| LinkedIn | App with the Sign In with LinkedIn using OpenID Connect product; set `Petrio:LinkedIn:ClientId` and `ClientSecret`; `openid profile` scopes | `/auth/linkedin/callback` |
| Mastodon | None; readers enter their server and an application with `read:accounts read:search write:statuses write:favourites` permissions is registered there | `/auth/mastodon/callback` |
| Bluesky | Set `Petrio:Bluesky:Enabled=true`; production metadata is served at `/client-metadata.json`; identity-only `atproto` permission | `/auth/bluesky/callback` |

Prefix callbacks with `Petrio:Origin` when registering provider applications.
Mastodon-compatible servers need to support dynamic app registration and the listed
scopes. Bluesky uses its special loopback client for local development; production
requires a public HTTPS origin without a custom port so providers can fetch metadata.
After sign-in, Petrio revokes the Bluesky session; it keeps no Bluesky tokens.

When a provider supplies a known public profile address, Petrio links it from the
reader's public ActivityPub profile. GitHub and Bluesky addresses are available
from their sign-in flows. LinkedIn's standard OpenID Connect profile does not
provide a profile URL, so no LinkedIn link is shown unless an address is available.
LinkedIn's separate `identityMe` API requires additional product access and
permission; Petrio does not request it.

Provider subjects, not display names or emails, identify users. Accounts from different
providers are not automatically merged. GitHub renames retain the same local identity.
LinkedIn sign-in verifies the ID token signature, issuer, audience and lifetime,
and requires the userinfo subject to match. Its authorization-code flow omits nonce
because LinkedIn does not advertise support for returning it in the ID token.
Pending logins are bound to the browser by
an HttpOnly cookie and expire after ten minutes.

Readers can sign in at `/account` to see and delete their comments known to Petrio
across articles, including comments awaiting review. Mastodon replies imported from
the reader's verified account are included when Petrio has received them. Deleting a
Mastodon comment also deletes the original status through the reader's Mastodon account.
Comments made with different providers remain in their separate accounts.

## Public conversation model

Each article's existing `/socialweb/notes/ARTICLE_ID` is the canonical discussion
root. Top-level Petrio comments reply to that note and are delivered to the existing
blog actor's inbox. Replies to comments target the selected comment instead. The
earlier Petrio roots remain available for compatibility, and
comments already published against those roots retain their original parent.
The embedded Fediverse guidance displays the Petrio address `/posts/ARTICLE_ID`.
Requests accepting ActivityPub JSON are redirected to the canonical note; browser
requests are redirected to the article. The router does not create a new note or
change the conversation's ActivityPub identity. If Petrio is unavailable, the
blog's fallback continues to provide the original note address.
A GitHub, LinkedIn or Bluesky reader's local commenting profile keeps its ActivityPub actor URL at `/ap/users/USER_ID`.
Search for it by its permanent handle, for example `mahomedalid_githubcom@discuss.maho.dev`.
The display name includes the provider (for example, `Maho Pacheco (GitHub)`).
LinkedIn supplies no public username, so Petrio uses its own reader ID rather than exposing the private sign-in identifier.
At sign-in, Petrio imports the provider's available profile picture for the public
ActivityPub profile. Pictures are copied locally, without publishing provider image
URLs that may expire. Existing GitHub profiles can use their public GitHub avatar
before the next sign-in; LinkedIn profiles need another sign-in to import a picture.
Remote servers may cache profile information and update it later.
GitHub and
LinkedIn visitors do not need a separate Fediverse account or a GoToSocial instance.
Mastodon comments and likes are posted through the reader's own Mastodon account, and
Petrio stores those actions for moderation and display.
Mastodon sign-in does not publish a new Petrio ActivityPub user identity.

The UI explains public federation before submission. Comments need explicit consent.
Article and comment likes are public too. Mastodon sign-in publishes comments and likes from the reader's
Mastodon account; other providers do not publish back to their source account.
Mastodon replies mention the blog's account and are public immediately, but appear on the blog only after approval when
moderation is enabled. Moderators can remove them from the blog, but cannot delete
them from the author's Mastodon account. The author can delete the original post using
the discussion widget or their Mastodon app.
Drafts remain in browser session storage during the redirect.

Public Fediverse replies received by Petrio enter the same thread.
Inbox deliveries need a valid HTTP signature from the activity's actor. Incoming authors
and public addressing are checked, and HTML is sanitized. Private messages are ignored.
The discussion actor announces new visible blog comments to its followers, including
Mastodon comments submitted through the widget. With moderation enabled, this happens
after approval. Petrio cannot announce replies it never receives or imports, and remote
servers may not deliver every announcement. Existing comments are not re-announced.
The widget offers Reply on approved top-level comments and displays their replies
one level deep. It does not offer Reply on replies. When Petrio receives a deeper
Fediverse reply to a known comment, it groups the reply beneath the original
top-level comment while retaining the actual federation target. Older imported
comments without recorded parent information remain in the top-level list.
Timestamps link to the original remote Fediverse comment when its address is
available. Petrio-authored comments link to their individual browser permalinks.
The Copy link action provides a Petrio permalink for any visible comment. It opens
the article and reveals the comment or reply, including on later pages. Pending,
removed, and unknown comments do not have publicly accessible permalinks.
If a parent is removed, its visible replies remain under a neutral placeholder.
The reply list loads on request and is paginated.
Deleting your comment removes its local content and queues an ActivityPub deletion if
it was published. Remote copies may remain.

The existing blog inbox continues to publish its static reply collections. The manual
check imports direct replies only; it does not crawl replies to comments. Remote servers
do not necessarily deliver every nested reply to Petrio. To import public direct replies
into the moderation queue, open the dashboard's Posts tab and
check an individual post or all posts. The all-posts check runs sequentially in the
browser; keep the dashboard open until it finishes. Readers can also request a check
from the discussion widget. A per-post cooldown avoids repeated checks within one minute.
The Posts tab can refresh the blog manifest without checking replies; otherwise the
manifest reloads at startup and hourly.

Automatic reply polling is off by default. Set `Petrio__AutoSyncReplies=true` to enable
it alongside `Petrio__RunWorker=true`. This does not control outbound federation jobs,
which still need `RunWorker`. Unchanged approved replies remain approved; edits
require another review, and removed or blocked replies are not reimported. A
remote HTTP 410 removes an imported reply. Collection pages beyond the existing
single-page blog format are not supported. Synchronization is not instantaneous,
and inaccessible replies or replies not delivered to the blog cannot be imported.
Without polling, remote edits and deletions may remain unnoticed until the next check,
unless Petrio receives them directly.
If Petrio is unavailable, the blog does not display unmoderated fallback replies.

Like counts include Petrio likes and Fediverse likes delivered to Petrio, not all
likes across every server. Only approved comments can be liked on the blog.
The existing blog inbox does not forward likes, so it is not a global count of
likes on the original note.

## Moderation and recovery

Comments from both local and remote authors await review by default. Pending comments
are visible in the widget only to their author. Mastodon comments are already public
on their original server; other pending comments are not federated by Petrio or served
as a public Note. Set `Petrio__Moderated=false` in the deployment environment to
make new comments visible without prior approval. The dashboard can still remove
comments and block authors. Existing pending comments remain pending until reviewed;
the setting does not approve them retroactively. New visible blog comments are also
queued for announcement by the discussion actor.

Set `Petrio__Moderated=true` to require approval for new comments again. The default
in the application configuration is `true`.

### Moderation dashboard

Open `/admin` (<https://discuss.maho.dev/admin> in production) and sign in with an
account listed in `Petrio:Admins`. The dashboard reuses reader sign-in; there are no
separate admin passwords. It shows what is waiting, published and blocked, plus the
Fediverse delivery queue. Approve, remove or block an author from each comment, and
unblock authors from the **Blocked** tab.

The dashboard also shows the main SQLite file size, excluding journal files, and
downloads a consistent database snapshot. The download contains private account
information and signing keys: store it securely and restrict access. It is not a
substitute for scheduled backups and a tested restore procedure.

`Petrio:Admins` is a list of handles, compared case-insensitively:

| Provider | Handle format | Example |
|----------|---------------|---------|
| Mastodon | `user@server` | `mapache@hachyderm.io` |
| GitHub | `github:login` | `github:octocat` |
| Bluesky | `bluesky:handle` | `bluesky:maho.dev` |
| LinkedIn | `linkedin:subject` | `linkedin:AbC123` |

Handles are recorded at sign-in, so accounts that signed in before this feature
existed must sign in again. Signed-in accounts that are not admins see a
"can't moderate" message.

### Command line

The command line uses the same moderation logic. Point it at the running
service's configuration and database:

```bash
dotnet run --project src/Petrio -- moderate list
dotnet run --project src/Petrio -- moderate approve COMMENT_ID
dotnet run --project src/Petrio -- moderate delete COMMENT_ID
dotnet run --project src/Petrio -- moderate block COMMENT_ID
dotnet run --project src/Petrio -- moderate jobs
```

On the deployed app, open SSH (Azure portal, or `az webapp ssh -g rg-badgefed -n petrio-maho`)
and pass the database settings explicitly:

```bash
cd /home/site/wwwroot
Petrio__Database=/home/data/petrio.sqlite Petrio__JournalMode=DELETE dotnet Petrio.dll moderate list
```

Blocking a comment's author removes that author's comments, likes and follower
subscriptions, rejects future comments, and queues deletions for their local comments.
Approval queues publication and a discussion-actor announcement.

Outbound federation is durable. Publication jobs and per-inbox deliveries are stored in
SQLite in the same transaction as the comment or like that caused them, and a background
worker sends them every five seconds. Transient failures retry with exponential backoff
for up to 12 attempts. Permanent rejections, such as HTTP 410, stop immediately. Failed
deliveries are kept for 30 days; `moderate jobs` lists them.

Back up the complete SQLite database using SQLite's backup facilities or stop the
service before copying its database and any journal files. It contains identities, sessions,
the actors' signing key, comments and queued activities. Protect it as private application
data; do not place it inside the static output or commit it. Changing or losing the
signing key can break federation. Run one service process, not multiple replicas.

## Production deployment

Petrio runs at <https://discuss.maho.dev> as the `petrio-maho` Linux web app in resource
group `rg-badgefed`, on the existing West US B2 plan `ASP-rgvocalfox-b5a4` shared with
BadgeFed. The `discuss` CNAME and `asuid.discuss` TXT records live in the `maho.dev`
zone in resource group `ducks`, and the certificate is an App Service managed certificate.
The database is `/home/data/petrio.sqlite`.

To redeploy, publish and push a zip package:

```powershell
dotnet publish src/Petrio/Petrio.csproj -c Release -o publish
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory("publish", "petrio.zip")
az webapp deploy -g rg-badgefed -n petrio-maho --src-path petrio.zip --type zip --clean true --restart true
```

Create the zip with `ZipFile` rather than older `Compress-Archive` versions, which can
write Windows path separators that break the folder layout on Linux.

## Before production

No hosting, provider registration, secrets or production configuration are supplied.
Do not treat passing local tests as a verified live OAuth or inter-server federation
deployment.

> [!WARNING]
> WAL is the default for local disk. App Service's persistent `/home` is shared
> storage: set `Petrio__JournalMode=DELETE` there. Keep one worker and one process.
> Do not enable scale-out or deployment slots against the same database. Rollback
> journaling avoids WAL's shared-memory requirement; it does not remove network-storage
> failure risks. Back up the database and verify writes survive restarts and redeployments.

For a single-site Linux App Service, reuse an existing compatible plan if it has
capacity, with the .NET 10 runtime stack. Set these application settings:

| Setting | Value |
|---------|-------|
| `WEBSITES_ENABLE_APP_SERVICE_STORAGE` | `true` |
| `ASPNETCORE_FORWARDEDHEADERS_ENABLED` | `true`, so rate limits use the client address |
| `Petrio__Origin` | The public HTTPS origin |
| `Petrio__BlogOrigin` | `https://maho.dev` |
| `Petrio__BlogActor` | The existing blog actor URL; defaults to `https://maho.dev/@blog` for this blog |
| `Petrio__Database` | `/home/data/petrio.sqlite` |
| `Petrio__JournalMode` | `DELETE` |
| `Petrio__PostManifest` | `https://maho.dev/discussion-posts.json`, refreshed hourly |
| `Petrio__Moderated` | `true` requires approval for new comments; `false` publishes them immediately |
| `Petrio__Admins__0` | Optional; overrides the first admin handle from `appsettings.json` |

Enable Always On for the delivery worker. Keep data outside `/home/site/wwwroot` so a
clean code deployment does not delete the database. No separately provisioned database
or disk is required for this arrangement.

1. Serve Petrio on the same site as the blog, for example `comments.maho.dev`, even if
   the product brand uses another domain such as petrio.io. Session cookies use HttpOnly,
   Secure and SameSite=Lax; an embedded iframe on an unrelated domain may have its cookies
   blocked. The widget also offers an independent conversation tab.
1. Run the service behind HTTPS with persistent storage and backups. Preserve the public
   paths and query strings at the reverse proxy.
1. Add outbound network restrictions at the host. Petrio limits request bodies and request
   rates and refuses private network destinations, but application checks do not replace
   network isolation.
1. Configure all four providers and verify each login with real test accounts.
   Provider approval and availability are outside this repository.
1. Test follow, reply, edit, like, undo and deletion with a real Mastodon server.
   Local tests cover signatures, object handling and delivery queuing with simulated servers,
   not cross-server delivery.
1. Set `serviceUrl` in the blog configuration to Petrio's origin and rebuild.
1. Provide a privacy and moderation policy and an account-data removal contact, monitor
   the pending queue and logs, and decide a backup and retention schedule.

Petrio does not expose web administration endpoints. Never put OAuth client secrets
into static JavaScript, `appsettings.json` or the blog's JSON configuration; use App
Service settings or user secrets.
