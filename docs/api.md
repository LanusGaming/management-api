# Management API: design (draft)

Status: **draft for review** (2026-12-16). Describes the API the new dashboard is built on. The
choices follow published guidelines (section 10); where those disagree, the reason for the pick is
given.

All paths are relative to `/api`.

## 1. All endpoints

**Now** = needed for the first dashboard pages (login, frame, Overview). **WIP** = sketched so the
structure has room for it; designed for real when its page is built. **Kept** = exists today and
keeps working unchanged until its page is redesigned.

| Endpoint | Status | Purpose | Section |
|---|---|---|---|
| `GET /user` | Now | who is logged in: id, name, role, or `null` | 3 |
| `POST /user` | Now | log in: creates a session, sets the cookie | 3 |
| `DELETE /user` | Now | log out: ends the session, deletes the cookie | 3 |
| `PATCH /user` | WIP | change your name or password | 3 |
| `GET /user/sessions` | WIP | your active sessions | 3 |
| `GET /users`, `POST /users` | WIP | admin: list, create users | 3 |
| `GET /users/{id}`, `PATCH /users/{id}`, `DELETE /users/{id}` | WIP | admin: one user | 3 |
| `GET /users/sessions`, `GET /users/{id}/sessions` | WIP | admin: active sessions | 3 |
| `GET /containers` | Now | all containers: name, stack, image, state, health (no numbers) | 4 |
| `GET /containers/{name}` | Now | one container, with the details for its info card | 4 |
| `POST /containers/{name}/start`, `/stop`, `/restart` | WIP | admin: container actions | 4 |
| `GET /containers/{name}/logs` | WIP | log lines, and live | 4 |
| `GET /metrics` | Now | metric history of the host and containers | 5 |
| `GET /metrics/stream` | Now | metric values, live, every second | 5 |
| `GET /metrics/units` | Now | every metric that exists, with its unit (formatting, widget settings) | 5 |
| `GET /events` | Now | events, newest first | 6 |
| `GET /events/stream` | Now | events live, including problem and container changes | 6 |
| `GET /events/{id}` | WIP | one event, for the detail page | 6 |
| `GET /events/counts` | WIP | events per time bucket, for Insights | 6 |
| `GET /states?open=true` | Now | current problems | 6 |
| `POST /states/{id}/end` | Kept | end an open problem by hand (no push) | 6 |
| `GET /states` (closed ones), `GET /states/{id}` | WIP | problem history, detail | 6 |
| `GET /notifications`, `POST /notifications/test` | Kept, WIP | sent pushes and emails; test send | 7 |
| `GET /plugins`, `POST /plugins/reload`, `POST /plugins/{plugin}/test/{source}/{output}` | Kept, WIP | admin: plugin status, reload, dry runs | 7 |
| `GET/PUT /user/layouts/{scope}/{platform}` | WIP | your widget layouts | 7 |
| `POST /hooks/{plugin}/{source}/{output}` | Kept | webhooks for apps (Backrest uses it); own token, not the session | 7 |

Metric values come only from `/metrics` and `/metrics/stream`. `/containers` describes containers;
it has no numbers.

## 2. Conventions

**Paths**
- Things are **plural nouns**, one item is addressed by its ID in the path: `/containers`,
  `/containers/jellyfin`.
- Nest only what **belongs to its parent** (`/users/{id}/sessions`), at most two levels deep.
- Lowercase; several words are joined with hyphens.
- **Actions** that aren't reading, creating, changing or deleting are `POST` to a verb under the
  thing: `/containers/jellyfin/restart` (the style of Docker and Gitea).

**Methods** express the intent on the same path: `GET` reads, `POST` creates (or runs an action),
`PATCH` changes some fields, `DELETE` removes. `GET` never has a body; everything that selects or
refines goes into query parameters.

**Query parameters**
- camelCase, the same names as the JSON fields.
- Several values: repeat the parameter (`?key=jellyfin&key=immich`).
- **Filters**: different parameters must all match (`?source=plugin.docker&key=jellyfin`); several
  values of one parameter mean any of them. There are no combined filter groups: a metric is named in
  full (`host.cpu.percent`, section 5), so one parameter selects any mix of series, and the few live
  events are sorted by the dashboard itself (section 8).
- `*` in a filter value stands for any characters, dots included.
- **Time windows**: either `range` (`90m`, `24h`, `7d`, ending now or at `to`) or `from` and `to`
  (RFC 3339). Never both `range` and `from`. Endpoints that cover a period have a **default window**
  (stated with each), so a request without one never returns the whole history. Where results are
  grouped into time buckets, `step` sets the bucket width (`1m`, `1h`).

**JSON**
- camelCase names. Times are RFC 3339 in UTC (`2026-12-16T10:24:48Z`), except in metric points
  (section 5).
- Units are part of a field's name (`…Bytes`, `…Seconds`); a metric's unit is listed by
  `/metrics/units` (section 5). Never guessed.
- Enums are lowercase text: `running`, `critical`.

**Lists** are an object, never a bare array, newest first:

```json
{ "items": [ … ], "next": "eyJpZCI6MTI1MH0" }
```

`next` is an opaque cursor: pass it back as `?after=…` for the following page. On the last page it
is left out. `limit` sets the page size (default 100, at most 1000). Small, fixed sets (the
containers) have no paging.

**Errors** follow RFC 9457 ("Problem Details"), media type `application/problem+json`:

```json
{
  "type": "/problems/not-found",
  "title": "Not found",
  "status": 404,
  "detail": "There is no container named jellyfn",
  "container": "jellyfn",
  "traceId": "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
}
```

- `type` names the kind of error; `title` describes that kind; `detail` explains this occurrence in a
  sentence that can be shown to the user as is.
- **Extra data are named fields**, fixed per `type` (above: `container`); section 9 lists them.
- `traceId` is in every error: the ID of the request in the server log.

## 3. Users and sessions

The auth API is merged into this one. A login is a **session**: a random ID in a cookie, with a row
in the database. There are no tokens in the browser and nothing to refresh.

**Now**

| Endpoint | |
|---|---|
| `GET /user` | Who is logged in: `{ "id", "name", "role" }`, read from the database on each call. `null` when nobody is, or when the account was deleted (which also ends its sessions). Not a `401`: "nobody" is an answer to this question |
| `POST /user` | Log in. Body `{ "username", "password" }`. Creates a session and sets the cookie: `204`, or `401` |
| `DELETE /user` | Log out: ends the current session and deletes the cookie: `204`. It doesn't touch the account (that's `DELETE /users/{id}`) |

These three and `/hooks` are the only endpoints that work without a session.

**WIP**

| Endpoint | |
|---|---|
| `PATCH /user` | your `name`, or your `password` (only together with `currentPassword`); not your role |
| `GET /user/sessions` | your active sessions (created, last used, device) |
| `GET /users`, `POST /users` | admin: all users; create one (`name`, `password`, `role`) |
| `GET /users/{id}`, `PATCH /users/{id}`, `DELETE /users/{id}` | admin: one user. The last admin can't be deleted or lose the role (`409`) |
| `GET /users/sessions`, `GET /users/{id}/sessions` | admin: all active sessions; one user's. User IDs are numbers, so `sessions` can't be mistaken for one |

**Roles**: `admin` and `viewer` (WIP: what a viewer may not do). Until then every user is an admin.

**The cookie** `session`: `HttpOnly` (scripts can't read it), `Secure` (HTTPS only),
`SameSite=Strict`, `Path=/api` (not sent with pages and static files). The browser sends it with
every API request and every stream by itself.

**Lifetime**: a session ends after **7 days without use** or **30 days after login**, whichever
comes first. Every request counts as use; "last used" is written at most once a minute.

**Storage**: table `Users` (`Id`, `Name`, `PasswordHash` (bcrypt), `Role`, `CreatedAt`) and table
`Sessions` (`Id` = SHA-256 of the cookie value, `UserId`, `CreatedAt`, `LastUsedAt`, `UserAgent`).
Only the hash is stored, so a copy of the database can't be used to log in. All sessions are held
in memory (loaded at startup, added on login, removed on logout); the database only keeps them across
restarts, so session rows changed there by hand only count after a restart. A session only stores its
user's id, so name and role are never out of date; deleting a user must also end their sessions in
memory.

**Protection against other sites** (CSRF): requests that change something (`POST`, `PATCH`,
`DELETE`) must carry an `Origin` header naming the dashboard's own address; otherwise `403`.
`SameSite=Strict` alone isn't enough, because every `*.patrick-dev.net` service counts as the same
"site".

**Login attempts** are limited to 10 per minute per address (`429`). fail2ban also bans after five
`401`s in 10 minutes, except for the LAN and Tailscale.

## 4. Containers

What containers exist and what state they're in. **No metric values**: those come from section 5.

```
GET /containers
{ "items": [ {
    "name": "jellyfin",
    "stack": "media",                 // compose project; null for containers outside compose
    "image": "jellyfin/jellyfin:10.11.4",
    "state": "running",               // Docker's: created, running, restarting, paused, exited, removing, dead
    "health": "healthy",              // healthy, unhealthy, starting, or null (no healthcheck)
    "startedAt": "…"
} ] }
```

All containers, stopped ones too; no paging (a server has a few dozen). Stacks have no endpoint of
their own: the dashboard groups by `stack`.

```
GET /containers/{name}
```

The same fields plus the details for the info card: `id`, `createdAt`, `imageId`, `restartPolicy`,
`ports`, `networks`, `mounts`, `labels`. WIP: `updateAvailable`.

**Live**: `/events/stream` sends an event with `source=docker.docker` whenever a container changes;
the dashboard then reloads that container (section 6).

**WIP** (admin): `POST /containers/{name}/start`, `…/stop`, `…/restart`;
`GET /containers/{name}/logs?tail=200`, plus a live variant.

## 5. Metrics

All numbers about the host and the containers. Every series has a **full name**: `host.<metric>` or
`container.<name>.<metric>`, e.g. `host.cpu.percent`, `container.jellyfin.net.rx`. The first parts
are the target, in the same `<type>.<name>` form as event sources, so a container may even be called
`host`.

**Host metrics**: `cpu.percent`, `cpu.iowait` (%, 100 = one full core, like `docker stats`),
`load.1`, `memory.used`, `memory.total` (bytes), `net.<interface>.rx` / `.tx` (bytes/s),
`disk.<name>.read` / `.write` (bytes/s), `disk.<name>.busy` (%), `temp.<chip>.<label>` (°C),
`fan.<chip>.<fan>` (RPM), `power.<zone>` (W).

**Container metrics**: `cpu.percent`, `memory.used` (bytes), `net.rx`, `net.tx`, `file.read`,
`file.write` (bytes/s).

**Selecting**: `metric`, repeatable. Each value is a full name or a pattern, `*` standing for any
characters: `container.jellyfin.*` (all of jellyfin), `container.*.cpu.percent` (every container's
CPU), `host.disk.*.busy`, `*` (everything). A series is included if any value matches it; without
`metric`, everything is. Patterns are compared with the full names of the series that exist, so
nothing has to be split apart or escaped. One catch: Docker allows dots in container names, so
`container.jellyfin.*` would also match a container called `jellyfin.old` (no container on this server
has a dot in its name).

### Units

```
GET /metrics/units
{ "items": [
    { "metric": "host.cpu.percent", "unit": "percent" },
    { "metric": "host.net.br0.rx", "unit": "bytesPerSecond" },
    { "metric": "container.jellyfin.memory.used", "unit": "bytes" }
] }
```

Every series that exists now: the host's (whatever disks, interfaces and sensors this machine has)
and the container metrics of every container Docker knows. Takes `metric` like the others.
**Units**: `percent`, `bytes`, `bytesPerSecond`, `celsius`, `rpm`, `watts`, `number` (e.g. `load.1`).
The API is the only place that knows them; the dashboard formats values by unit and builds the choices
in widget settings from this list. It changes rarely: the dashboard keeps it and reloads it when a
container is created or removed.

### Points: one shape for history and live

Both answer an object keyed by full metric name, each with its points, oldest first:

```
{ "host.cpu.percent": [ { "time": 1766052000000, "avg": 21.4, "min": 3.0, "max": 88.2 }, … ] }
```

A point is one bucket: when it starts, and the average, smallest and largest value in it. `time` is in
milliseconds since 1970 (UTC) instead of the usual RFC 3339, so charts can use it directly. A metric
without data is left out.

### History

```
GET /metrics?metric=host.cpu.percent&range=24h&step=5m
```

- **Window**: default `range=1h`.
- **`step`**: the bucket width. Buckets start at whole multiples of it. How fine it can be depends on
  how far back the window goes: 1 s up to a day, 1 min up to 30 days, 5 min up to a year, then 15 min.
  It has to be a multiple of that resolution; anything else is a `400`, never changed silently, since
  the answer doesn't repeat the step. Without `step`: the finest there is for the window.
- `step` reads the coarsest rollup it's a multiple of. Rollups are filled by TimescaleDB jobs every
  bucket interval, so their most recent bucket may still be missing.

### Live

```
GET /metrics/stream?metric=host.cpu.percent&metric=container.jellyfin.net.rx
```

Every second one message, `event: metrics`, with one point per metric: the newest sample, so `avg`, `min`
and `max` are equal and `time` is when it was measured. The first message comes right after connecting;
it's `{}` if nothing has been measured yet (right after the API started). Only running containers have
live values.

## 6. Events and problems

An **event** is something that happened. A **problem** (internally a *state*) is a condition that
lasts, opened and ended by events, e.g. "jellyfin is down".

Every event has the same shape:

| Field | |
|---|---|
| `id` | stored events only |
| `source` | where it comes from, as `<type>.<name>`: `plugin.<plugin>` for a plugin's events (`plugin.docker`, `plugin.backrest`; the API's own are `plugin.plugins`), `docker.docker` for Docker reporting that a container changed (created, started, stopped, removed, paused, renamed, health changed; not healthcheck runs) |
| `event` | its name; for `docker.docker`, Docker's action (`start`, `die`, `destroy`, …) |
| `key` | what it is about; for `docker.docker` and `plugin.docker`, the container name |
| `time`, `severity`, `message`, `data` | |
| `state` | the problem it opened, repeated or ended, or `null`. A problem ending is an event too, with `state.endedAt` set |

**Filters** (the same on all three endpoints): `source` (`*` stands for any name:
`source=plugin.*`), `event`, `state` (`true`: only events linked to a problem; `false`: only
others), `key`, `severity`.

Stored events are plugin events, so for `GET /events` and `GET /states` a source must be `*` or
`plugin.<name>` to find anything; `docker.docker` events and problems ending only come through the
stream. `*` works the same in `event` and `key`.

| Endpoint | |
|---|---|
| `GET /events` | stored events (plugin events; `docker.docker` events are only live). Window: default `range=24h`. Paged |
| `GET /events/stream` | everything as it happens: `event: event`, `data`: one event. Takes the filters too; the dashboard opens it without any (section 8) |
| `GET /states?open=true` | current problems, newest first; filters `source`, `event`, `key`, `severity`. No window: open means now |

**WIP**: `GET /events/{id}`; `GET /events/counts?step=1h` (events per bucket, for Insights);
`GET /states` for closed problems (with a window), `GET /states/{id}` (with its events and
notifications), `POST /states/{id}/end`.

## 7. Kept from the current API, and later additions

These keep working as they are today, with the conventions of section 2 applied when their pages are
redesigned:

- `GET /notifications`, `POST /notifications/test?channel=ntfy|email`: sent pushes and emails; test
  send.
- `GET /plugins`, `POST /plugins/reload`, `POST /plugins/{plugin}/test/{source}/{output}`: admin.
- `POST /hooks/{plugin}/{source}/{output}`: webhooks for apps, with their own token.

WIP: `GET/PUT /user/layouts/{scope}/{platform}`: your widget layout of `overview`, `container`,
`stack`, … for `desktop` or `phone`.

## 8. Streams in general

`/metrics/stream` and `/events/stream` are Server-Sent Events, read with the browser's own
`EventSource`: it sends the session cookie and reconnects by itself. When the session has ended, a
stream answers `401`, and `EventSource` stops instead of retrying. A comment line (`: connected`)
right after the headers gets them through the proxies at once, so `EventSource` reports the stream as
open immediately; another (`: ping`) every 15 s keeps idle connections open. Nothing is replayed after
a reconnect.

**In the dashboard** there is **one connection per stream**, so a page holds at most two: browsers
allow only 6 connections per server over HTTP/1.1, which the Vite dev server uses, and an open stream
occupies one for as long as it runs.
- **Metrics**: each widget names the series it wants (`host.cpu.percent`); the dashboard opens the
  stream with all of them (`?metric=…&metric=…`) and reopens it when the set changes, waiting a moment
  so that several changes cause one reconnect. Everything (`*`) would be about 9 KB/s with 58
  containers, which matters on a phone.
- **Events**: opened without filters, since there are only a few a minute; the dashboard decides which
  lists an event concerns.

What arrives goes into TanStack Query's cache:
- metric values with `setQueryData`, so widgets read them like any other data;
- `docker.docker` events reload that container's `GET /containers/{name}`;
- events with a `state` update or reload the problem lists, others the event lists.

After a reconnect, lists reload once. The manager closes the streams while the browser tab is
hidden.

## 9. Error types

| `type` | Status | Extra fields |
|---|---|---|
| `/problems/invalid-input` | 400 | `errors`: field name → list of messages, e.g. `{ "range": ["Invalid range '7x', …"] }` |
| `/problems/not-logged-in` | 401 | |
| `/problems/forbidden` | 403 | |
| `/problems/not-found` | 404 | the identifying field, e.g. `container`, `user`, `state` |
| `/problems/conflict` | 409 | depends on the case, e.g. `user` for the last admin |
| `/problems/too-many-requests` | 429 | `retryAfterSeconds` (also as the `Retry-After` header) |
| `/problems/server-error` | 500 | none: details only in the server log, found by `traceId` |

The `type` values are names, not pages to open (as Zalando recommends). Status codes: `400` invalid
input, `401` not logged in, `403` not allowed, `404` not found, `409` conflicts with the current
state, `429` too many requests.

## 10. Sources

| Choice | Based on |
|---|---|
| Plural nouns, IDs in the path, filters in the query, no body on GET | Google AIP-121, 122, 132; Azure guidelines; Docker, Grafana |
| Nest only what belongs to its parent, shallow | Zalando ("only if it cannot exist without its parent", at most 3 levels) |
| Actions as `POST /thing/{id}/verb` | Docker Engine API, Gitea. Google and Azure use `…/{id}:verb` instead |
| `/user` for yourself, `/users` for everyone, one path per thing with the method as intent | Gitea, GitHub |
| Lists as an object with a cursor, left out on the last page, paging from the start | Google AIP-158, Azure (`nextLink`), Zalando (`items`, `next`) |
| Errors as Problem Details with named extension fields | RFC 9457, Zalando; ASP.NET Core supports it natively |
| `from`/`to`/`step`, series as `[time, value]` lists | Prometheus HTTP API (`query_range`) |
| camelCase query parameters | Google, Azure (Zalando uses snake_case) |
| Dotted metric names selected with `*` patterns | Graphite metric paths and globs (`servers.*.cpu.load`; there `*` stays within one part, here it may span dots, so container names need no special case) |
| Units listed next to the metrics, not in every value | Prometheus metadata API (`/api/v1/metadata`: type, help text and unit per metric) |
| Streams next to the endpoint they mirror; one connection per stream in the browser | MDN `EventSource` (6 connections per server over HTTP/1.1) |
| Reload what changed instead of rebuilding state from events | TanStack Query maintainer's recommendation (invalidation); Kubernetes "list, then watch" |
| No tokens in URLs | OWASP REST Security Cheat Sheet |
| Session cookie for a single app with its own backend | Framework defaults (ASP.NET, Rails, Django); IETF "OAuth 2.0 for Browser-Based Applications" (keep tokens out of the browser) |

## 11. Code layout

One folder per area, each with its controller(s) and response types:

```
Features/
  Users/          login, logout, /user, /users, sessions, the cookie handler, the Origin check
  Containers/     GET /containers…, actions, logs, the docker.docker events
  Metrics/        GET /metrics, /metrics/stream, the collectors
  Events/         events, states, /events/stream
  Notifications/
  Plugins/        /plugins (the plugin engine itself stays in Plugins/)
  Hooks/
Data/             AppDbContext, migrations
```

## 12. Migration

1. **Users and sessions** in this API: tables, cookie handling, the Now endpoints of section 3. For a
   short time the old access tokens are still accepted, so nothing breaks while the rest changes.
2. **Copy the accounts** from `auth_database` (names, password hashes; both become `admin`).
3. **The other Now endpoints** (sections 4 to 6). The old ones they replace are removed in the same
   step: the old dashboard stops working here, and the new one goes live with the pages built so far.
4. **Remove** the `auth_api` and `auth_database` containers, their secrets in `.env`, and the old
   token support.
