# Telemetry buffer (store and forward)

Code: `src/Pulse.Edge.Storage/Buffering/`. Goal: keep every reading for up to **7 days** without the cloud, as far as the disk allows, on anything from a Raspberry Pi to a server.

```
poller ─> memory ─(after 3-5 s)─> block files <data dir>/buffer/001796342400.db, …401.db, …
            │ live lane: first, at once        │ backlog lane: oldest first, limited speed
            └──────────────> cloud <───────────┘
```

- **Memory first.** Rows the cloud takes within the memory time are never written to disk, which is what saves an SD card. Rows still waiting are written together in one transaction. A normal stop writes them too; a power cut loses at most the memory time.
- **Block files.** Each file is a small SQLite database that only grows and is deleted whole:

  ```sql
  CREATE TABLE Frames (Id INTEGER PRIMARY KEY, DataSourceId TEXT, TsMs INTEGER, Metrics TEXT, Qualities TEXT);
  CREATE TABLE Meta   (AckedThrough INTEGER, MinTsMs INTEGER, MaxTsMs INTEGER, Closed INTEGER /* one row */);
  ```

  A new file starts after 2-64 MB (1/256 of the limit) or one hour. "Delivered" is one number, `AckedThrough`, so sending does not rewrite rows. After a crash the last few rows can be sent twice; the cloud treats them as the same readings.
- **When space runs out** the oldest file is deleted: over the size limit, disk nearly full, or older than 7 days. When something else fills the disk, the buffer gives back only what the reserve needs and always keeps 64 MB. A disk check that fails changes nothing. The age rule waits until the clock ran normally for one hour, so a wrong time cannot empty the buffer. Each loss is a `BUFFER_DATA_LOSS` Critical event with the count and time range.
- **A damaged file** is renamed to `.damaged` and reported; the other files are still sent.
- **Refused rows.** Rows the cloud refuses go to `RejectedTelemetry` in `edge.db` with the reason, newest 10,000 kept. A request refused as a whole (400, 413) is cut in half until the bad row is alone. After three single rows in a row, the newest row of the batch is tried: if that gets a 400 too, the address is the problem (a proxy, for example), so the rows stay in the buffer and the operator is told. The Buffer page exports them, sends them again as late rows (`POST /api/buffer/rejected/retry`), or deletes them.
- **Upgrade.** Rows in the old `QueueTelemetry` table move into block files at the first start. If the disk is full then, the edge still starts, the rows stay in the table, and the move is tried again every minute. An older version does not read block files, so let the buffer empty before going back to one.

## Sending (`SyncService`)

Example: the line comes back at 14:00 after two hours without internet.

| Time | Live lane | Backlog lane |
|---|---|---|
| 14:00:00 | rows from the last 30 s | 500 rows from 12:00:00 on, `"historical": true` |
| 14:00:01 | rows from 14:00:00 | the next 500 rows |

- **Live** is a row that has waited up to 30 seconds. It is sent from memory, even when it was also written to disk. After that it is backlog.
- **`historical: true`** goes on a backlog row that is older than one already sent for the same source. The cloud stores it, but does not judge alarms by it. A backlog row that is still the newest of its source is sent unmarked, so a slow source that hit a short drop still triggers its alarm. A row older than a day is always marked. After a restart the edge does not know what it sent, so it marks the backlog.
- **The cloud must say it understands both the mark and the header:** each 202 lists `"supports": ["historical", "backlog-header"]`. When the latest answer lacks either, everything goes in one line, oldest first and unmarked, as before. So edge and cloud can be updated in any order. Right after a start no answer is known yet: if a backlog waits, it goes first, and its answer tells.
- **Paused history** (`quota_exceeded`): the cloud keeps nothing, so the backlog stays on disk. One row a minute asks whether recording is back. The 7-day and size limits still apply.
- **A request refused as a whole** (400, 413) is cut in half until the bad row is alone; only that row is set aside. Requests are at most 500 rows and about 900 KB (the server's limit is 1 MB). One that takes over 10 s, or gets no answer, makes the next ones half as big; quick ones grow again.
- Energy figures in the cloud can be wrong until the backlog has landed: the first live meter reading after an outage carries all the consumption of the outage. The cloud recalculates the affected hours later.
- **Counters need time order.** The cloud finds a counter reset by comparing one reading with the next: 5000 → 5100 → 0 → 68 is 168 hours, but 5000 → 68 alone loses them. So a live request carries the header `X-Pulse-Backlog: waiting` while a backlog waits behind it. The cloud then keeps those live rows away from its counters, and the backlog feeds them, oldest first. Counters stand still until the backlog has arrived. When the backlog is gone, also when its files were deleted because of age or size, the header stops and counters go on with live rows. A reset during the catch-up itself, or while history is paused, can still lose the hours since the last counted reading.

## Limits

Chosen from the machine; every value can be set on the Buffer page (`PUT /api/buffer/settings`, null = automatic).

| Profile | Machine | Size limit | Keep free | Memory | Catch-up speed |
|---|---|---|---|---|---|
| Small | ARM, or under 3 GB memory or 64 GB disk | up to 4 GB | 1 GB | 5 s | 500 rows/s |
| Standard | everything else | up to 20 GB | 5 GB | 3 s | 2,000 rows/s |
| Server | 8+ cores, 16 GB+ memory, 500 GB+ disk | up to 100 GB | 10 GB | 3 s | 5,000 rows/s |

The automatic size is a quarter of the free space, up to the profile's limit. The reserve is never more than 5 % of the disk. The memory time is longer than the 2 s the sender pauses when it has nothing to do; shorter, and rows reach the disk while the cloud answers. The Buffer page shows how many days that holds at the measured rate. Rule of thumb: a row of 10 values is about 550 bytes, so 10 sources read every second need about 3.3 GB for 7 days.

## Traps

- One `TelemetryBuffer` per directory per process (`TelemetryBuffer.ForDirectory`). Never open a second one on the same directory in production code.
- In split mode the API and the Agent each write their own files in the same directory. That is why a file is marked `Closed` before it is deleted: on Linux a write to a deleted file succeeds and the data is gone.
- `CloudTakesLateRows` is known only in the process that uploads. In split mode the API therefore refuses "send again".
- Pollers must never wait for the disk: `Enqueue` only takes the memory lock.
