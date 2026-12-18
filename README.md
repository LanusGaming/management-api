# Management Api

Backend for a self-hosted Docker container dashboard: polls the Docker Engine API directly
over its Unix socket plus the host's procfs/sysfs, stores container and host metric history in
TimescaleDB, and streams live updates to the frontend ([dashboard](../dashboard)) over Server-Sent Events. Logins are
sessions in an HttpOnly cookie, handled by this API itself. The API is described in [docs/api.md](docs/api.md).

## How it works

- `MetricsCollector` is a `BackgroundService` that polls `/containers/json` on the Docker
  socket on a fixed interval, then fetches `/stats` and `/json` (inspect) per container
  concurrently. CPU percent and memory usage are derived the same way `docker stats` does
  (delta of cumulative CPU usage against the host's CPU time; memory usage minus page cache,
  handling both cgroups v1 (`cache`) and v2 (`inactive_file`) layouts).
- Docker's network counters are cumulative since container start, so the collector turns them
  into bytes per second against its previous sample of the same container (0 on the first sample
  and after a restart resets the counters).
- File I/O per container (bytes read from / written to regular files) comes from the
  [fileio-tracer](fileio-tracer) sidecar, not from Docker's blkio stats: on Unraid, I/O on
  `/mnt/user` is done by the shfs FUSE process, which blkio charges it to. `/proc/<pid>/io` doesn't
  work either: `rchar`/`wchar` include sockets and pipes, and `read_bytes` doesn't see reads
  through FUSE. The tracer is an eBPF program that counts only reads and writes on regular files
  (through FUSE too) per cgroup; `FileIoReader` reads its totals file once per poll. Page-cache
  hits count as reads; memory-mapped files, io_uring and sendfile/splice aren't counted. While the
  tracer isn't running, the file I/O values are null.
- Each poll is persisted to Postgres/TimescaleDB (only for containers with `UptimeSeconds > 0`,
  i.e. currently running) and pushed to any subscribed SSE clients via `Broadcaster`,
  an in-memory pub/sub over `System.Threading.Channels`, which also keeps the latest snapshot
  for `/api/metrics/stream`.

- `HostMetricsCollector` samples the host on the same interval (see [Host metrics](#host-metrics))
  and stores one row per metric in `HostMetrics`.

## Storage tiers

TimescaleDB does the downsampling and cleanup itself (set up by the `TimescaleTiers` and
`HostAndFileMetrics` migrations). The same tiers exist for `ContainerMetrics` and `HostMetrics`:

| Source | Resolution | Kept for |
|---|---|---|
| `ContainerMetrics` / `HostMetrics` (hypertables, hourly chunks) | raw samples (1 s) | 1 day |
| `…1m` (rollup hypertable) | 1 min avg/min/max | 30 days |
| `…5m` (rollup hypertable) | 5 min avg/min/max | 1 year |
| `…15m` (rollup hypertable) | 15 min avg/min/max | forever |

The rollups are plain hypertables filled by TimescaleDB jobs (`rollup_container_metrics`,
`rollup_host_metrics`) every bucket interval, all computed from the raw samples (no averages of
averages). They used to be continuous aggregates, which can't get new columns without being
rebuilt from the raw data, losing all older history with it; a rollup table takes `ADD COLUMN`
(old rows stay NULL) plus a new version of its procedure. Each run recomputes the last 3/6/12
hours and overwrites those buckets. That window stays inside the raw retention on purpose:
recomputing a range whose raw samples are already gone would write empty buckets. Container
metrics are keyed by container name, so history continues when a container is recreated with a
new id.

## Endpoints

All endpoints, their parameters, responses and errors are in [docs/api.md](docs/api.md). In short:

| Endpoint | |
|---|---|
| `GET /api/user`, `POST /api/user` (log in), `DELETE /api/user` (log out) | sessions in an HttpOnly cookie |
| `GET /api/containers`, `GET /api/containers/{name}` | containers and their state, asked from Docker at request time |
| `GET /api/metrics`, `GET /api/metrics/stream` | host and container metrics: history, and live every second |
| `GET /api/events`, `GET /api/events/stream` | plugin events, problems and (live only) Docker's container changes |
| `GET /api/states?open=true`, `POST /api/states/{id}/end` | current problems; ending one by hand |
| `GET /api/plugins`, `POST /api/plugins/reload`, `POST /api/plugins/{plugin}/test/{source}/{output}` | plugin status, reload, dry runs |
| `GET /api/notifications`, `POST /api/notifications/test` | sent pushes and emails; test send |
| `POST /api/hooks/{plugin}/{source}/{output}` | webhooks for apps, with their own token instead of the session |

Everything except login and webhooks needs a session. Errors are RFC 9457 problem details.

## Host metrics

| Metric | Unit | Source |
|---|---|---|
| `cpu.percent`, `cpu.iowait` | % (100 = one core, like the container CPU) | `/proc/stat` |
| `memory.used`, `memory.total` | bytes (used = total − available) | `/proc/meminfo` |
| `load.1` | 1 min load average | `/proc/loadavg` |
| `net.<interface>.rx`, `.tx` | bytes/s, for `Host:NetworkInterfaces` | `/sys/class/net` |
| `disk.<name>.read`, `.write` | bytes/s, physical devices | `/proc/diskstats` |
| `disk.<name>.busy` | % of time with I/O in flight | `/proc/diskstats` |
| `temp.<chip>.<label>` | °C, for `Host:TemperatureLabels` (NVMe chips are named `nvme0`, …) | `/sys/class/hwmon` |
| `fan.<chip>.<label or fanN>` | RPM, every fan | `/sys/class/hwmon` |
| `power.<zone>` | W, Intel RAPL (`package-0`, `core`, `uncore`) | `/sys/class/powercap` |

Disk names are Unraid's (`disk1`, `cache`, `flash`, …), read from `disks.ini`, since the `sdX`
letters can change between boots. `/proc/stat`, `meminfo`, `loadavg` and `diskstats` aren't
namespaced, so the container's own `/proc` already shows the host.

## Running it

Needs the Docker socket mounted read-write and a Postgres/TimescaleDB connection. For host metrics it
also needs the host's `/sys` at `Host:SysPath` and Unraid's `/var/local/emhttp` at `Host:EmhttpPath`, and for file I/O the tracer's totals file at
`FileIo:CountersPath` (read-only; see `compose.example.yml`). Without them those metrics are
just missing.

```
ConnectionStrings__DefaultConnection=<postgres connection string>
MetricsCollectionIntervalMillis=1000
DefaultHistoryRange=1h
TZ=Europe/Berlin                                  # times in messages
Plugins__Path=/plugins
Notifications__Ntfy__Url=http://ntfy
Notifications__Ntfy__Token=<write-only ntfy token>
Notifications__Email__To=<address for fallback emails>
Notifications__Email__From=Server monitoring <noreply@patrick-dev.net>
Notifications__ClickUrl=https://dashboard.patrick-dev.net
```

```
dotnet run
```

Migrations run automatically on startup. See `compose.example.yml` for the full multi-service
setup (dashboard + management-api + TimescaleDB + fileio-tracer).

## Stack

ASP.NET Core (.NET 10), EF Core + Npgsql, TimescaleDB, cookie sessions (bcrypt), Server-Sent Events.
