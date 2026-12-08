# Monitoring plugins: specification

Status: **draft for review** (2026-12-07). Nothing here is implemented yet.

Plugins tell management-api what to watch, which events to derive from it and when to notify.
Everything an app-specific integration needs lives in its plugin. The API only provides the
building blocks: source types, the expression language, storage and notification channels.

```
sources ──(outputs with declared data)──▶ events ──(severity)──▶ notifications
```

- A **source** connects to something (Docker, a webhook, a log, …) and *emits outputs*.
  Each output declares the data fields it carries.
- An **event** fires on a source output or on another event, if its condition holds. It
  declares its own data and a message, and is stored. An event with a severity is what used to
  be a "problem".
- **Notifications** decide which events get pushed where and how. Defaults per severity cover
  most cases; plugins can override them per severity or per event.

---

## 1. Files

### 1.1 Layout

The plugin folder is `/mnt/user/appdata/dashboard/plugins` on the host, mounted read-only at
`/plugins` in management_api.

```
plugins/
  notifications.default.yaml   # global notification defaults (section 6), not a plugin
  docker.yaml             # a plugin as a single file
  kemono/                 # a plugin as a folder
    plugin.yaml
    .env                  # variables only this plugin can see
```

- **Plugin id** = file name without `.yaml`, or folder name. Must match `[a-z][a-z0-9-]*`
  (so `notifications.default.yaml` can never be mistaken for a plugin).
- A folder plugin needs a `plugin.yaml`. Other files in the folder are ignored, except `.env`.
- Files and folders starting with `.` or `_` are ignored (handy for disabling a plugin by renaming it).

### 1.2 Loading and reloading

- The API watches the folder with a file watcher. A changed plugin is validated as a whole and
  only swapped in if it is valid. If a change is ever missed, `POST /api/plugins/reload` reloads
  everything by hand. (To verify in testing: the watcher sees edits made over SMB and in Unraid's
  file manager. If not, the folder gets mounted from the pool path `/mnt/cache/…` instead of
  `/mnt/user/…`.)
- **A broken plugin keeps running its last valid version.** If it never loaded successfully, it
  doesn't run. The other plugins are unaffected.
- Errors are listed in `GET /api/plugins` with file, line, column and message. A failed load
  also creates an event (`plugins.load_failed`, warning), so you get a push.
- See section 7.4 for what happens to open states and pending checks on reload.

### 1.3 Top-level keys of a plugin file

| Key | Required | Content |
|---|---|---|
| `description` | no | Free text, shown in `GET /api/plugins` |
| `sources` | yes | Section 3 |
| `events` | yes | Section 4 |
| `notifications` | no | Section 6 |

Unknown keys are an error.

---

## 2. Variables (`.env`)

```
# comment
KEMONO_TOKEN=abc123
QUOTED="value with spaces"
```

- One `NAME=value` per line, optional double quotes, `#` starts a comment line.
- `${NAME}` is replaced with the value from **this plugin's own `.env`**. Nothing else is visible:
  not management_api's environment, not other plugins' variables.
- `${NAME}` is allowed anywhere in **`sources`** except `type`: settings (a token, a path),
  `cron` schedules, `key` and `data`. It is not allowed in `events` or `notifications`.
- The value is pasted in as text before the line is read. In settings that's all there is to it;
  in expressions (`key`, `data`) a text value needs quotes around it: `key: '"${PLAN}"'`,
  `if name == "${CONTAINER}"`. Values containing `"` would break out of such a string, so keep
  them simple.
- A secret used in `data` becomes part of every event of that output (and can end up in pushes);
  keep tokens in settings.
- An unknown variable is a load error.
- Changing `.env` reloads the plugin; the API itself doesn't restart.

---

## 3. Sources

```yaml
sources:
  <source name>:
    type: <source type>
    <type-specific settings>
    emits:
      <output name>:
        key: <expression>             # optional: a data field, or e.g. '"fixed"'
        data:
          <field>: <expression over the raw input>
```

- Source and output names: `[a-z][a-z0-9_]*`. An output is referenced as `<source>.<output>`,
  e.g. `docker.event`.
- `data` maps raw input to named fields. The raw input is available under a variable name the
  source type defines (`event` for Docker), and its structure is the original one (e.g. Docker's
  JSON). **Only fields declared here exist from then on.**
- Every output also has `time` (when it happened, as reported by the source; otherwise when it
  was received).
- `key` is an expression over the output's data fields that identifies *what* the output is
  about (a container, a disk, a creator). Events inherit it, and windows only look at events with the same key (section 5.6).
  Usually it just names a field (`key: container`), but it can be computed (`key: lower(container)`)
  or fixed: `key: '"appdata"'` (the outer quotes are YAML's, the inner ones make it a string).
  A fixed key is useful for outputs without data, e.g. a `cron` check that should only look at
  one plan's backups (section 3.4).
  Without `key`, the output has no key (`null`).
- How many outputs a source type has, and what they are called internally, is defined per type.
  You name them.
- Some types have settings per output, next to `key` and `data` (e.g. a `cron` output's schedule).

### 3.1 Source type `docker`

The Docker Engine's event stream (`/events`, the same as `docker events`), container events only.

| Setting | Default | Meaning |
|---|---|---|
| `include` | all containers | Only these container names |
| `exclude` | `[]` | Container names to ignore, applied after `include` |

Names may contain `*` as a wildcard, e.g. `immich*`.

- Exactly **one output**. Raw variable: `event`, a Docker event message:
  ```json
  { "Type": "container", "Action": "die", "time": 1796674107,
    "Actor": { "ID": "031562d0816e…",
               "Attributes": { "name": "jellyfin", "image": "…", "exitCode": "137", "…": "labels" } } }
  ```
  Docker sends all attribute values as strings. Actions include `create`, `start`, `kill`, `die`,
  `stop`, `restart`, `destroy`, `oom`, `pause`, `unpause`, `health_status: healthy`,
  `health_status: unhealthy` and the healthcheck noise `exec_create: …`, `exec_start: …`,
  `exec_die`.
- **Added by the source:** `Actor.Attributes.imageId`, the ID of the container's image, on
  `create`, `start`, `destroy` and the synthetic `state` messages. Docker only sends the image
  *name*, which stays the same (e.g. `gitea/gitea:latest`) when an update pulls a new image; the ID
  is what changes. It's looked up with one Docker API call per such event.
- **Current state at (re)connect.** Docker only keeps a short backlog of events, so what happened
  while the API was down can't be replayed. Instead, after every (re)connect the source emits one
  **synthetic** message per container: `"Action": "state"` with these extra attributes:

  | Attribute | Values |
  |---|---|
  | `status` | `running`, `exited`, `paused`, `restarting`, `created`, `dead` |
  | `health` | `healthy`, `unhealthy`, `starting`, `none` |
  | `exitCode` | last exit code |
  | `synthetic` | `"true"` |

  This lets plugins end states that resolved in the meantime (container running again, healthy
  again) and open states that are true right now (unhealthy). Crashes that happened while the API
  was down **can't be reconstructed**: an exited container doesn't say whether it was stopped on
  purpose.

### 3.2 Source type `plugin`

Events about the plugin itself. No settings, no key, no data.

| Output | Fires |
|---|---|
| `loaded` | once whenever the plugin is loaded: at API start and on every (re)load |

Typical use: making sure a check also exists when an expected event never happens at all.

```yaml
sources:
  plugin:
    type: plugin
    emits:
      loaded: {}
  backrest: …

events:
  backup_missing: |
    warning on backup_done, plugin.loaded if !within(26h, backup_done)
    message "No backup has finished in 26 h"
    end on backup_done
```

(`backup_done` here is an event defined on the Backrest source, so `within` can look for it.)

### 3.3 Source type `webhook`

Apps send HTTP requests to the API. **Every output is its own endpoint:**

```
POST /api/hooks/<plugin>/<source>/<output>      (GET and PUT work too)
```

| Setting | Required | Meaning |
|---|---|---|
| `token` | yes | The secret a sender must present; put it in the plugin's `.env` and write `token: ${NAME}` |

- **Token:** as `Authorization: Bearer <token>`, as the password of Basic auth (any user name, which
  is what the *arr apps offer), or as `?token=<token>` in the URL. The URL form can end up in access
  logs; prefer the others where the sender allows it. Wrong or missing: 401.
- **Answer:** 202 as soon as the request is queued, before any rule runs. Unknown plugin, source or
  output: 404. Bodies over 1 MiB: 413.
- **How senders reach it:** containers over the Docker network `hooks`
  (`http://management_api:8080/api/hooks/…`); senders outside Docker (e.g. Unraid itself) over the
  dashboard's address on the LAN (`https://dashboard.patrick-dev.net/api/hooks/…`).
- **Raw variable:** `request`:

  | Field | Content |
  |---|---|
  | `request.body` | JSON parsed into fields and lists; form data (`x-www-form-urlencoded`) as fields; otherwise `null` |
  | `request.text` | the body as text |
  | `request.headers` | the headers, names in lowercase, e.g. `request.headers.title` |
  | `request.query` | the URL parameters |
  | `request.method`, `request.content_type` | as sent |

  Credentials never reach plugins: `Authorization`, `Cookie` and the `token` URL parameter are left out.
- **Time:** when the request was received.

```yaml
sources:
  sonarr:
    type: webhook
    token: ${SONARR_TOKEN}
    emits:
      grab:                       # /api/hooks/arr/sonarr/grab
        key: series
        data:
          series:  request.body.series.title
          episode: request.body.episodes[0].title
      health:                     # /api/hooks/arr/sonarr/health
        data:
          message: request.body.message
```

### 3.4 Source type `cron`

Outputs that fire on a schedule: daily reports, regular checks ("has anything happened since
yesterday?"). No source settings and no data; a `key` can be set as a fixed text (section 3).
**Every output has its own schedule:**

| Output setting | Required | Meaning |
|---|---|---|
| `cron` | yes | When the output fires, as a cron expression |

- **Expressions:** the usual 5 fields `minute hour day-of-month month day-of-week` (`15 3 * * *`
  = every day at 03:15, `0 8 * * 1` = Mondays at 08:00, `*/10 * * * *` = every 10 minutes), 6
  fields with seconds first, or a macro: `@hourly`, `@daily` (= `@midnight`), `@weekly`,
  `@monthly`, `@yearly`. `L`, `W` and `#` work as in Quartz (`0 9 L * *` = 09:00 on the last
  day of each month). Quote expressions that start with `*` or `@`, as YAML requires.
- **Time zone:** the API's (`TZ`), daylight saving included. A time that doesn't exist on the
  night the clocks go forward fires once right after the jump (02:30 → 03:00); a time that
  exists twice when they go back fires once.
- **Missed runs are skipped:** nothing fires for runs that fell into a time the API wasn't
  running, and a run is also dropped if it couldn't fire within a minute of its time. The next
  run is always counted from now.
- **Time:** the scheduled time (03:15:00), not the moment the run was processed.
- Reloading a plugin keeps an output's next run as long as its schedule stays the same.
  `GET /api/plugins` shows the next run of every cron output.

```yaml
sources:
  clock:
    type: cron
    emits:
      morning: { cron: "0 8 * * *" }
      # With the key of the backups it checks (backup_done is keyed by plan)
      appdata: { cron: "0 9 * * *", key: '"appdata"' }

events:
  # A morning summary of the night's backups (no key: counts every plan)
  backup_report: |
    info on clock.morning
    message "{{ count(-24h, backup_done) }} backups in the last 24 h"

  # Only the appdata plan's backups count here
  appdata_missing: |
    warning on clock.appdata if !within(-26h, backup_done)
    message "No {{ key }} backup in 26 h"
```

---

## 4. Events

### 4.1 What an event is

- **Name:** `[a-z][a-z0-9_]*`, unique within the plugin. It can't collide with keywords, function
  names or the severity names `debug`, `info`, `warning`, `critical`. Stored as `<plugin>.<name>`, e.g. `docker.crashed`.
- **`on`:** one or more triggers, comma-separated: source outputs (`docker.event`), other events
  of this plugin (`unexpected_die`). The event is evaluated when any of them fires.
- **`if`** (optional): condition, see section 5. Without it, the event fires every time.
- **data** (`->` or `data:`): the fields this event carries (4.4).
- **`message`:** a text template (section 5.8). Required if the event has a severity. Without
  one, the stored message is `<event>: <key>`, e.g. `unexpected_die: jellyfin`.
- **severity** (optional): `debug`, `info`, `warning` or `critical` (see 4.5 for what each
  means for storage and notifications).
- **`end`** (optional): makes the event a **state** instead of a **moment** (4.3).

### 4.2 Three ways to write an event

**Inline:** one statement. Line breaks are whitespace. Use YAML's `|` for anything longer than a
line: inside `|`, YAML doesn't interpret anything (otherwise `: ` inside a message breaks the file).

```
[severity] on <triggers> [if <condition>] [-> <data>] [message "<template>"]
           [end on <triggers> [if <condition>] [message "<template>"]]
```

The parts always come in this order.

```yaml
events:
  die: on docker.event if docker.event.action == "die" -> *

  down: |
    critical on unexpected_die if !within(60s, start) -> *
    message "{{ key }} stopped unexpectedly and didn't come back"
    end on start, running
```

**Block:** YAML keys.

```yaml
  down:
    severity: critical
    on: unexpected_die
    if: "!within(60s, start)"
    data: "*"
    message: "{{ key }} stopped unexpectedly and didn't come back"
    end:
      on: start, running
      message: "{{ key }} is running again after {{ duration }}"
```

Block keys: `severity`, `on`, `if`, `data`, `message`, `end`. `end` is either a string
(inline form without `end`) or a block with `on`, `if` and `message`.

**Mixed:** block keys whose values use the inline form, e.g.
`on: unexpected_die if !within(60s, start) -> *`. If `on:` contains `if` or `->`, the separate
`if:` / `data:` keys are not allowed for that event (load error, no guessing which one wins).
The same applies to `end:`.

YAML notes — two kinds of values have to be written with `|` or in quotes:
- values **containing `: `** (a colon followed by a space) anywhere. The language itself never
  needs it (data fields use `=`), so this only happens with text such as `"Error: disk full"`.
  Without quotes, YAML reads the colon as the start of a new key;
- values **starting with** `!`, `*`, `&`, `[`, `{` or `|`/`>` (e.g. `if: !within(…)`), which have
  a special meaning at the start of a YAML value.

The validator reports both with a hint instead of YAML's own error. Single-quoted YAML (`'…'`) is
handy for one-line expressions that contain double quotes.

### 4.3 Moments and states

- **Moment** (no `end`): each firing is one occurrence. A moment with a severity notifies every
  time it fires (subject to cooldown, 6.3).
- **State** (has `end`): firing **opens** the state for the event's key. While it is open for that
  key, further firings are **repeats**: counted, stored, no new notification. The `end` clause
  closes the open state for the key of the event that triggered it.
- An `end` whose condition looks into the future (e.g. `if !within(2m, die)`) is decided when that
  window is over. Until then the state stays open.
- A closed state stores its duration. End messages and reports can use it.
- There is at most **one open state per event and key**. Choose the key so that things which can
  be broken at the same time get different keys (per container, per disk, …).
- **Ends come first:** when a trigger arrives, all `end` clauses it can satisfy are evaluated
  before anything it could open. So one trigger can close an old state and start the next one,
  instead of being counted as a repeat of the old one (5.7).

### 4.4 Data

```
-> *                                   pass on all fields of the trigger
-> exit_code = die.exit_code            only these fields
-> *, restarts = count(-1h, die)        all fields of the trigger, plus these
```

- In block form, `data:` takes the same text without the arrow: `data: "*, restarts = count(-1h, die)"`
  (quoted, because it starts with `*`). A YAML map is also accepted: `data: { exit_code: die.exit_code }`.
- Without data, the event carries no fields of its own. It still has `key` and `time`.
- With several triggers, `*` takes the fields of whichever trigger fired.
- **`key`:** inherited from the trigger. A data field named `key` overrides it,
  e.g. `-> *, key = docker.event.image`.
- `time` is the time of the **trigger**, not the time the event was decided (5.6).

### 4.5 Severity, storage and notifications

| Severity | Stored | Notifies |
|---|---|---|
| none | only as long as a window still needs it (see below), then deleted | never |
| `debug` | forever | never |
| `info`, `warning`, `critical` | forever | per the notification rules (section 6) |

- **Events without severity** are building blocks. Each is kept exactly as long as the longest
  `within`/`count` window that refers to it (plus a 1 h margin), then deleted. An event no window
  refers to isn't stored at all; it's only passed on to the events that trigger on it.
- **`debug`** is for events you want kept (e.g. for reports or for looking at later) without
  them ever being pushed.

---

## 5. Expressions

Used in `if`, in data, in `{{ }}` inside messages, and in source `data` mappings.

### 5.1 Values

| Type | Literals | Notes |
|---|---|---|
| null | `null` | missing values |
| bool | `true`, `false` | |
| number | `3`, `-1`, `2.5` | one number type (64-bit floating point) |
| string | `"text"`, escapes `\"` `\\` `\n` | |
| duration | `30s`, `10m`, `26h`, `7d`, `2w`, `-30s` | units s, m, h, d, w; can be negative |
| time | — | only from data (`x.time`) and `now()` |
| list | — | only from data, e.g. a JSON array in a webhook body |

### 5.2 Operators (highest precedence first)

| Operators | Meaning |
|---|---|
| `.` `[…]` | field access: `docker.event.action`, `die.exit_code`; list item: `x[0]` (first), `x[-1]` (last); out of range gives null |
| `!` `-` (unary) | not, negate |
| `*` `/` `%` | arithmetic |
| `+` `-` | arithmetic; `+` also joins strings; time ± duration, time − time → duration |
| `<` `<=` `>` `>=` | comparison of numbers, strings, durations, times |
| `==` `!=` | equality |
| `&&` | and |
| `\|\|` | or |

Parentheses group as usual. There is no implicit type conversion: `"137" == 137` is a load error
when the types are known, otherwise false. Use `int()`.

### 5.3 Null

- Accessing a field that doesn't exist (in the raw input or on a trigger that didn't fire) gives
  `null`. Accessing an *undeclared* field of an output or event is a **load error**.
- `==` / `!=` work with null: `null == null` is true, `null != 0` is true.
- `<` `<=` `>` `>=` with a null operand are false. Arithmetic with null gives null.
- `!null` is true; `&&` and `||` treat null as false.
- An `if` that comes out null counts as false.
- Functions return null if a required argument is null (except `coalesce`, `string`).

### 5.4 References

| In | Name | Means |
|---|---|---|
| source `data` | the type's raw variable (`event`) | the raw input |
| event `if` / data | `<source>.<output>` | the output that fired, with its declared fields |
| event `if` / data | `<event>` | the event that fired, with its declared fields |
| anywhere in an event | `x.key`, `x.time` | key and time of a trigger |
| messages | bare field names, `key`, `time` (5.8) | the event's own data |

If an event has several triggers, the ones that didn't fire are `null`.

### 5.5 Functions

**Time**

| Function | Result |
|---|---|
| `within(duration, event)` | true if at least one occurrence of `event` lies in the window |
| `count(duration, event)` | number of occurrences of `event` in the window |
| `first(duration, event)` | the earliest occurrence of `event` in the window, or `null` |
| `last(duration, event)` | the latest occurrence of `event` in the window, or `null` |
| `now()` | current time |

**Conversion and text**

| Function | Result |
|---|---|
| `int(x)`, `float(x)` | number from string or number; null if not a number |
| `string(x)` | text form of any value (`"null"` for null) |
| `choose(condition, a, b)` | `a` if the condition is true, otherwise `b`; only the chosen one is evaluated |
| `coalesce(a, b, …)` | first argument that isn't null |
| `length(x)` | number of items of a list, or characters of a text |
| `join(list, sep)` | the items as text, separated by `sep` (null items as empty text) |
| `before(s, sep)`, `after(s, sep)` | part before / after the first `sep`; `before` returns `s` and `after` returns null if `sep` doesn't occur |
| `contains(s, part)`, `starts_with(s, p)`, `ends_with(s, p)` | bool |
| `lower(s)`, `upper(s)`, `trim(s)` | string |
| `matches(s, regex)` | bool (.NET regex, 1 s timeout) |
| `capture(s, regex, group)` | text of a named or numbered group, null if no match |

### 5.6 Windows: `within`, `count`, `first`, `last`

- **Origin:** a window starts at the **time of the event being evaluated** (its trigger time).
- **Negative duration = the past:** `[t + d, t]`, including events at exactly `t` but never the
  event currently being decided. **Positive duration = the future:** `(t, t + d]`.
- **`first` / `last`** return the occurrence itself: its declared data plus `key` and `time`, so
  `last(-30s, die).exit_code` works and is type-checked at load time. Nothing found gives `null`
  (and so does any field of it). With equal timestamps, the order of arrival decides.
  `within(d, e)` is the same as `first(d, e) != null`.
- **Second argument:** the name of an event of this plugin, nothing else. To look for something
  more specific, define a building-block event for it and look for that:
  ```
  oom_die:  on die if die.exit_code == 137
  …       if count(-1h, oom_die) >= 2
  ```
- **Same key:** only candidates with the same key as the event being evaluated count. If that
  event has no key (e.g. one triggered by `plugin.loaded`), the window isn't restricted by key.
- **When it is decided:** if a condition contains any future window, the whole condition is
  evaluated **once**, when its longest future window ends. Past windows are still measured from
  `t`. Such pending checks are stored; if the API is down when one is due, it runs right after
  startup and still only sees events inside its window.
- **Only events are searchable.** Source outputs aren't stored; to look back at something, define
  an event for it.
- **Retention follows from this:** the longest window (of any of the four functions) naming an
  event decides how long events without severity are kept (4.5).
- **Limits:** windows can reach at most 30 days in either direction.

### 5.7 Evaluation order

When a source output fires, the events triggered by it are evaluated, then the events triggered by
those, and so on. Within one step, **all `end` clauses are evaluated first**, then the events
that could open or fire, each in the order of the file. An event fires at
most once per trigger. Cycles (A on B, B on A, also through more events) are a load error. Looking
at your own past (`within(-1h, crashed)` inside `crashed`) is allowed.

### 5.8 Messages

- A string with `{{ expression }}` placeholders: `"{{ key }} crashed (exit code {{ exit_code }})"`.
  `\{{` gives a literal `{{`.
- Available names: the event's **own** data fields, `key`, `time`, plus the functions, so
  `{{ count(-10m, unexpected_die) }}` works. `end` messages also have `duration` and the data of
  the occurrence that opened the state.
- Formatting: durations as text ("12 min", "1 h 5 min"), times as local time (`14:03`, or
  `2026-12-07 14:03` if not today), numbers without trailing zeros, null as empty.
- The finished message is stored with the event; changing the template later doesn't rewrite old
  events.

---

## 6. Notifications

Connection settings for the channels (ntfy URL and token, the email sender and recipient) are part
of the API's configuration, not of plugin files.

### 6.1 Structure

Notification settings are a map whose keys are **severity names** or **event names**. Every entry
has the same shape:

```yaml
<severity or event>:
  on_trigger:            # when the event fires (a moment) or opens (a state)
    ntfy:  { … }
    email: { … }
  on_end:                # when a state ends; not allowed for moments
    ntfy:  { … }
    email: { … }
```

**ntfy settings**

| Setting | Values | Meaning |
|---|---|---|
| `enabled` | `true` / `false` | whether this channel is used |
| `priority` | `min`, `low`, `default`, `high`, `urgent` | how loud the push is on the phone (see below) |
| `topic` | topic name | which ntfy topic; separate topics can get their own sound/vibration settings in the app |
| `delay` | duration | see 6.3 |
| `cooldown` | duration | see 6.3 |
| `repeat` | duration or `off` | `on_trigger` only: remind again at this interval while the state stays open |
| `fallback` | `email` / `off` | what happens if ntfy still fails after its retries (6.4) |

ntfy priorities on Android: `min` only appears in the list (no sound, no status bar icon); `low`
shows in the drawer without sound or vibration; `default` normal sound and vibration; `high` long
vibration and a pop-up; `urgent` very long vibration bursts and a pop-up, and can be allowed to break
through Do Not Disturb.

**email settings**

| Setting | Values | Meaning |
|---|---|---|
| `enabled` | `true` / `false` | whether this channel is used |
| `important` | `true` / `false` | sets the "high importance" flag (shown by Thunderbird and Outlook; Gmail mostly ignores it) |
| `delay`, `cooldown` | duration | see 6.3 |
| `repeat` | duration or `off` | `on_trigger` only, as for ntfy |

Durations are written as in expressions (`0s`, `10m`, `6h`).

### 6.2 Defaults and overrides

**`plugins/notifications.default.yaml`** contains only the four severities, `debug` excluded, and
**every setting with its value**. This is the file as shipped:

```yaml
critical:
  on_trigger:
    ntfy:  { enabled: true,  priority: high,    topic: server, delay: 0s, cooldown: 0s, repeat: off, fallback: email }
    email: { enabled: false, important: true,   delay: 0s, cooldown: 0s, repeat: off }
  on_end:
    ntfy:  { enabled: true,  priority: low,     topic: server, delay: 0s, cooldown: 0s, fallback: off }
    email: { enabled: false, important: false,  delay: 0s, cooldown: 0s }

warning:
  on_trigger:
    ntfy:  { enabled: true,  priority: default, topic: server, delay: 0s, cooldown: 0s, repeat: off, fallback: email }
    email: { enabled: false, important: false,  delay: 0s, cooldown: 0s, repeat: off }
  on_end:
    ntfy:  { enabled: true,  priority: low,     topic: server, delay: 0s, cooldown: 0s, fallback: off }
    email: { enabled: false, important: false,  delay: 0s, cooldown: 0s }

info:
  on_trigger:
    ntfy:  { enabled: true,  priority: low,     topic: server, delay: 0s, cooldown: 0s, repeat: off, fallback: off }
    email: { enabled: false, important: false,  delay: 0s, cooldown: 0s, repeat: off }
  on_end:
    ntfy:  { enabled: false, priority: low,     topic: server, delay: 0s, cooldown: 0s, fallback: off }
    email: { enabled: false, important: false,  delay: 0s, cooldown: 0s }
```

- A missing setting or severity in this file is a load error, so it always describes the complete
  defaults. If the file is missing or invalid, the values above are used and the error is reported
  like a plugin error.
- **A plugin's `notifications:` section** may contain severity entries (apply to all events of that
  severity in this plugin) and event entries (apply to that one event), each with only the settings
  that should differ:

  ```yaml
  notifications:
    warning:                          # all warnings of this plugin
      on_trigger: { ntfy: { delay: 10m } }
      on_end:     { ntfy: { delay: 10m } }
    crash_loop:                       # just this event
      on_trigger:
        email: { enabled: true }      # also send an email
        ntfy:  { repeat: 6h }
  ```

- **Which value applies:** for every single setting, the most specific source that sets it wins:
  1. the event's entry in the plugin
  2. the plugin's entry for the event's severity
  3. `notifications.default.yaml`
- Severity names are reserved: no event can be called `debug`, `info`, `warning` or `critical`.
- Entries for events with **no severity or `debug`** are a load error (those never notify), as is
  `on_end` for a moment and `repeat` under `on_end`.

### 6.3 Timing

- **`on_trigger.delay`** — states: push only if the state is still open after the delay; if it
  ends earlier, nothing is sent at all, not even an end push. Moments: the push is sent later.
- **`on_end.delay`** — push the end only if the state hasn't **reopened** within the delay. Together
  with the trigger delay this suppresses flapping (e.g. a disk that is hot, cools down, and is hot
  again during heavy load).
- **`cooldown`** — at most one push per event, key and channel within this time. Skipped pushes are
  recorded as `suppressed`.
- **`repeat`** — while a state stays open, the trigger push is sent again at this interval.
- **Repeats of a state** (it fires again while already open) never push.

### 6.4 Content and delivery

- **Title:** `<plugin>: <event> (<key>)`. **Body:** the event's message (the end message for end
  pushes). Each push links to the dashboard.
- **Email:** sender "Server monitoring <monitoring-noreply@patrick-dev.net>", subject = the title,
  body = the message.
- **Retries:** ntfy is retried after 10 s, 1 min and 5 min; then `fallback` applies. With
  `fallback: email`, the push goes out as an email even though email isn't `enabled` for it.
- Every push and email is recorded: what, where, when, result.

---

## 7. Validation and runtime

### 7.1 Load errors

Every error names the file, line and column.

- YAML syntax, unknown keys, missing required keys, invalid names, reserved names
- unknown source type, invalid source settings, unknown `${VARIABLE}`, `${…}` outside `sources`
- references to unknown sources, outputs, events or fields; field access on undeclared fields
- expression syntax and type errors (e.g. `"a" > 3`, `within` without a duration, `within`/`count`
  with anything other than an event name)
- a severity (other than `debug`) without a message
- conflicting forms (`on:` with inline `if` plus an `if:` key)
- cycles between events; windows longer than 30 days
- notification entries for unknown events, for events without severity or with `debug`, `on_end`
  for a moment, unknown settings or invalid values; an incomplete `notifications.default.yaml`

### 7.2 Runtime errors

Errors while evaluating (e.g. a regex timeout) skip that one evaluation, are logged and visible in
`GET /api/plugins`, and create a `plugins.runtime_error` event (warning, with a cooldown of 1 h per
plugin), so a broken rule doesn't fail silently.

### 7.3 Storage

- **Events:** every occurrence, with plugin, name, key, time, severity, message, data, the state it
  belongs to and the source output or event that triggered it. Retention per 4.5.
- **States:** open and closed, with start, end, duration and repeat count.
- **Pending checks:** future windows waiting to be decided.
- **Notifications:** every push or email: what, where, when, result.

### 7.4 Reloading a plugin

- Open states of events that still exist with the same name stay open, even if the event's
  definition changed.
- Open states of events that were removed are closed without notification.
- Pending checks of events whose definition changed or that were removed are dropped.
- `plugin.loaded` fires after the reload.

---

## 8. Example: `plugins/docker.yaml`

```yaml
description: Container crashes, out-of-memory kills and failing healthchecks

sources:
  docker:
    type: docker
    include: ["*"]
    exclude: []
    emits:
      event:
        key: container
        data:
          container: event.Actor.Attributes.name
          action:    before(event.Action, ":")             # "health_status: unhealthy" → "health_status"
          health:    choose(event.Action == "state", event.Actor.Attributes.health, trim(after(event.Action, ":")))
          status:    event.Actor.Attributes.status          # only on synthetic "state"
          exit_code: int(event.Actor.Attributes.exitCode)
          image:     event.Actor.Attributes.image
          image_id:  event.Actor.Attributes.imageId

events:
  # Building blocks: no severity, never notify
  kill:      on docker.event if docker.event.action == "kill"
  die:       on docker.event if docker.event.action == "die" -> *
  start:     on docker.event if docker.event.action == "start"
  running:   on docker.event if docker.event.action == "state" && docker.event.status == "running"
  oom:       on docker.event if docker.event.action == "oom"
  create:    on docker.event if docker.event.action == "create" -> *
  destroy:   on docker.event if docker.event.action == "destroy" -> *
  unhealthy: on docker.event if docker.event.health == "unhealthy"
  healthy:   on docker.event if docker.event.health == "healthy"

  # A die that nobody asked for: no kill in the 30 s before it
  unexpected_die: on die if !within(-30s, kill) -> *

  crashed: |
    warning on unexpected_die if unexpected_die.exit_code != 0 -> *
    message "{{ key }} crashed (exit code {{ exit_code }})"
    end on start, running if !within(2m, die) message "{{ key }} has been running again for 2 min"

  crash_loop: |
    critical on unexpected_die if count(-10m, unexpected_die) >= 3 -> *
    message "{{ key }} crashed {{ count(-10m, unexpected_die) }} times in 10 min"
    end on start, running if !within(10m, die)

  down: |
    critical on unexpected_die if !within(60s, start) -> *
    message "{{ key }} stopped unexpectedly (exit code {{ exit_code }}) and didn't come back"
    end on start, running message "{{ key }} is running again after {{ duration }}"

  out_of_memory: |
    critical on oom
    message "{{ key }} was killed for running out of memory"
    end on start, running if !within(2m, die)

  # Recreated with a different image (e.g. by the 04:00 updates); kept for the reports
  updated: |
    debug on create if within(-5m, destroy) && last(-5m, destroy).image_id != create.image_id
    -> *, old_image_id = last(-5m, destroy).image_id
    message "{{ key }} was updated to a new image"

  unhealthy_container: |
    warning on unhealthy
    message "{{ key }} is unhealthy"
    end on healthy message "{{ key }} is healthy again after {{ duration }}"

# No notifications section: the severity defaults apply.
```

What this does:

- **The 04:00 updates** send `kill` before every `die`, so they never count as unexpected.
- **A crash** pushes a warning. If the container then crash-loops or stays down, there are
  separate critical pushes. A clean recovery ends each state with a quiet push.
- **After an API restart** the synthetic `state` messages end states that recovered in the
  meantime (`running`, `healthy`) and open `unhealthy_container` for containers that are unhealthy
  right now.

---

## 9. Open points

- **Source types** beyond `docker`, `plugin`, `webhook` and `cron` (`log`, `file`, `folder`, `metrics`, `poll`,
  `email`, …): specified one at a time when they're implemented.
- **Conditions across plugins**: not supported; possible later.
- **Several open states per event and key at the same time** (e.g. a "multiple" flag): left out
  for now; which open instance an `end` would close needs a rule first.
- **An inline form for notification settings**, like the one for events.
- **Email digests** (e.g. one morning email with the night's warnings): possible later, together
  with the reports.
- **Unraid's own notifications**: to be looked at separately.
- **Server shutdown / reboot:** to confirm in testing that Docker sends `kill` before `die` then,
  otherwise every reboot would look like crashes.
